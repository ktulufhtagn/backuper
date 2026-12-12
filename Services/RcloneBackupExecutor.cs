using System.Diagnostics;
using Backuper.Configuration;
using Backuper.Data;
using Backuper.Models;
using Microsoft.Extensions.Options;

namespace Backuper.Services;

/// <summary>Executes rclone, records the result, and sends start and completion notifications.</summary>
public sealed class RcloneBackupExecutor(
    BackupDbContext database,
    IWindowsNotifier notifier,
    IBackupPathProvider pathProvider,
    IOptions<BackupOptions> options,
    ILogger<RcloneBackupExecutor> logger) : IBackupExecutor
{
    /// <inheritdoc/>
    public async Task ExecuteAsync(string scheduledDate, CancellationToken cancellationToken)
    {
        var backupOptions = options.Value;
        var startedAt = DateTimeOffset.Now;
        var logFilePath = BuildLogFilePath(pathProvider.LogDirectory, startedAt);

        Directory.CreateDirectory(Path.GetDirectoryName(logFilePath)!);

        var execution = new BackupExecution
        {
            ScheduledDate = scheduledDate,
            StartedAtLocal = startedAt,
            StartedAtUtc = startedAt.ToUniversalTime(),
            Status = BackupStatus.InProgress,
            LogFilePath = logFilePath
        };

        database.BackupExecutions.Add(execution);

        var state = await database.GetOrCreateStateAsync(cancellationToken);
        state.LastBackupStartedAtLocal = startedAt;
        state.LastBackupStartedAtUtc = startedAt.ToUniversalTime();
        state.LastBackupStatus = BackupStatus.InProgress;
        await database.SaveChangesAsync(cancellationToken);

        try
        {
            await notifier.NotifyBackupStartingAsync(cancellationToken);
            var rcloneResult = backupOptions.UseVolumeShadowCopy
                ? await VolumeShadowCopy.ReadAsync(backupOptions.SourcePath,
                    source => RunRcloneAsync(backupOptions, source, logFilePath, cancellationToken), cancellationToken)
                : await RunRcloneAsync(backupOptions, backupOptions.SourcePath, logFilePath, cancellationToken);
            var completedAt = DateTimeOffset.Now;

            execution.CompletedAtLocal = completedAt;
            execution.CompletedAtUtc = completedAt.ToUniversalTime();
            execution.ExitCode = rcloneResult.ExitCode;
            execution.Status = rcloneResult.ExitCode == 0 ? BackupStatus.Succeeded : BackupStatus.Failed;
            execution.ErrorMessage = rcloneResult.ExitCode == 0
                ? null
                : BuildFailureMessage(rcloneResult, logFilePath);

            state.LastBackupCompletedAtLocal = completedAt;
            state.LastBackupCompletedAtUtc = completedAt.ToUniversalTime();
            state.LastBackupStatus = execution.Status;

            if (rcloneResult.ExitCode == 0)
            {
                state.LastSuccessfulBackupAtLocal = completedAt;
                state.LastSuccessfulBackupAtUtc = completedAt.ToUniversalTime();
            }

            await database.SaveChangesAsync(cancellationToken);
            if (rcloneResult.ExitCode == 0)
                logger.LogInformation("Backup completed successfully. Log: {LogFilePath}", logFilePath);
            else
                logger.LogError("Backup failed: {Error}. Log: {LogFilePath}", execution.ErrorMessage, logFilePath);

            await notifier.NotifyBackupFinishedAsync(
                execution.Status,
                logFilePath,
                execution.ErrorMessage,
                CancellationToken.None);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var completedAt = DateTimeOffset.Now;

            execution.CompletedAtLocal = completedAt;
            execution.CompletedAtUtc = completedAt.ToUniversalTime();
            execution.Status = BackupStatus.Interrupted;
            execution.ErrorMessage = "Backup interrupted because the service or application is stopping.";

            state.LastBackupCompletedAtLocal = completedAt;
            state.LastBackupCompletedAtUtc = completedAt.ToUniversalTime();
            state.LastBackupStatus = BackupStatus.Interrupted;

            await database.SaveChangesAsync(CancellationToken.None);
            logger.LogWarning("Backup interrupted while service is stopping. Log: {LogFilePath}", logFilePath);

            await notifier.NotifyBackupFinishedAsync(
                execution.Status,
                logFilePath,
                execution.ErrorMessage,
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            var completedAt = DateTimeOffset.Now;

            execution.CompletedAtLocal = completedAt;
            execution.CompletedAtUtc = completedAt.ToUniversalTime();
            execution.Status = BackupStatus.Failed;
            execution.ErrorMessage = exception.Message;

            state.LastBackupCompletedAtLocal = completedAt;
            state.LastBackupCompletedAtUtc = completedAt.ToUniversalTime();
            state.LastBackupStatus = BackupStatus.Failed;

            await database.SaveChangesAsync(CancellationToken.None);
            logger.LogError(exception, "Backup failed before rclone completed. Log: {LogFilePath}", logFilePath);

            await notifier.NotifyBackupFinishedAsync(
                execution.Status,
                logFilePath,
                execution.ErrorMessage,
                CancellationToken.None);
        }
    }

    private async Task<RcloneProcessResult> RunRcloneAsync(
        BackupOptions options,
        string sourcePath,
        string logFilePath,
        CancellationToken cancellationToken)
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var configPath = ResolveRcloneConfigPath(options);
        logger.LogInformation(
            "Launching rclone as {Account}. Executable: {Executable}. Config: {ConfigPath}",
            identity.Name, options.RcloneExecutable, configPath ?? "rclone account default");
        if (configPath is not null && !File.Exists(configPath))
            throw new FileNotFoundException(
                $"The rclone configuration file is missing or inaccessible to {identity.Name}. " +
                "Check Backup:RcloneConfigPath and the service account's read permissions.", configPath);

        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = options.PowerShellExecutable,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };

        process.StartInfo.ArgumentList.Add("-NoProfile");
        process.StartInfo.ArgumentList.Add("-NonInteractive");
        process.StartInfo.ArgumentList.Add("-ExecutionPolicy");
        process.StartInfo.ArgumentList.Add("Bypass");
        process.StartInfo.ArgumentList.Add("-Command");
        process.StartInfo.ArgumentList.Add(BuildPowerShellRcloneCommand(options, sourcePath, logFilePath));
        process.StartInfo.Environment["PATH"] = BuildRefreshedPath();

        process.Start();

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
            var output = await outputTask;
            var error = await errorTask;
            return new RcloneProcessResult(process.ExitCode, output, error);
        }
        catch
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }

            throw;
        }
    }

    private static string BuildLogFilePath(string logDirectory, DateTimeOffset startedAt)
    {
        var fileName = $"backup_{startedAt:yyyyMMdd_HHmmss}.log";
        return Path.GetFullPath(Path.Combine(logDirectory, fileName));
    }

    private static string BuildPowerShellRcloneCommand(BackupOptions options, string sourcePath, string logFilePath)
    {
        var arguments = new List<string>
        {
            "copy",
            sourcePath,
            options.Destination,
            "--use-json-log",
            "--stats", "5s",
            "--stats-log-level", "INFO",
            "--transfers",
            options.Transfers.ToString(),
            "--b2-upload-concurrency",
            options.B2UploadConcurrency.ToString(),
            "--bwlimit",
            options.UploadBandwidthLimit,
            "--log-file",
            logFilePath,
            "--log-level",
            "INFO"
        };

        foreach (var pattern in (options.ExcludePatterns ?? []).Where(pattern => !string.IsNullOrWhiteSpace(pattern)))
        {
            arguments.Add("--exclude");
            arguments.Add(pattern);
        }

        var configPath = ResolveRcloneConfigPath(options);
        if (configPath is not null)
        {
            arguments.Add("--config");
            arguments.Add(configPath);
        }

        var rcloneCommand = string.Join(" ", arguments.Select(QuotePowerShellArgument));
        var quotedLogFilePath = QuotePowerShellArgument(logFilePath);

        return string.Join(Environment.NewLine, new[]
        {
            "$ErrorActionPreference = 'Stop'",
            "try {",
            $"    $resolvedRclone = Get-Command -Name {QuotePowerShellArgument(options.RcloneExecutable)} -CommandType Application -ErrorAction Stop",
            $"    & ($resolvedRclone.Source) {rcloneCommand}",
            "    $exitCode = if ($null -eq $global:LASTEXITCODE) { if ($?) { 0 } else { 1 } } else { [int]$global:LASTEXITCODE }",
            $"    if ($exitCode -eq 0 -and -not (Test-Path -LiteralPath {quotedLogFilePath} -PathType Leaf)) {{",
            $"        [Console]::Error.WriteLine('rclone exited with code 0 but did not create the expected log file: ' + {quotedLogFilePath})",
            "        exit 1",
            "    }",
            "    exit $exitCode",
            "} catch {",
            "    [Console]::Error.WriteLine($_.Exception.Message)",
            "    [Console]::Error.WriteLine('User: ' + [System.Security.Principal.WindowsIdentity]::GetCurrent().Name)",
            "    [Console]::Error.WriteLine('RcloneExecutable: ' + " + QuotePowerShellArgument(options.RcloneExecutable) + ")",
            "    [Console]::Error.WriteLine('PATH: ' + $env:PATH)",
            "    exit 1",
            "}"
        });
    }

    private static string QuotePowerShellArgument(string value)
    {
        return $"'{value.Replace("'", "''")}'";
    }

    private static string? ResolveRcloneConfigPath(BackupOptions options)
    {
        return string.IsNullOrWhiteSpace(options.RcloneConfigPath)
            ? null
            : Path.GetFullPath(Environment.ExpandEnvironmentVariables(options.RcloneConfigPath), AppContext.BaseDirectory);
    }

    private static string BuildRefreshedPath()
    {
        var paths = new[]
        {
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine)
        };

        return string.Join(
            Path.PathSeparator,
            paths
                .OfType<string>()
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .SelectMany(path => path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Select(Environment.ExpandEnvironmentVariables)
                .Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private string BuildFailureMessage(RcloneProcessResult result, string logFilePath)
    {
        string? logDetails = null;
        try { logDetails = RcloneFailureDetails.Read(logFilePath); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not read the rclone error details from {LogFilePath}.", logFilePath);
        }

        var summary = $"rclone exited with code {result.ExitCode}.";
        var details = string.Join(
            Environment.NewLine,
            new[] { logDetails, result.StandardError, result.StandardOutput }
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!.Trim()));

        const int maxDetailsLength = 1800;
        if (details.Length > maxDetailsLength) details = details[..maxDetailsLength] + "…";
        return details.Length == 0 ? summary : $"{summary}{Environment.NewLine}{details}";
    }

    private sealed record RcloneProcessResult(int ExitCode, string StandardOutput, string StandardError);
}
