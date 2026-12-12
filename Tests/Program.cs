using Backuper.Desktop;
using Backuper.Models;
using Backuper.Services;
using System.Text.Json;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        const string sample = """{"stats":{"bytes":5242880,"totalBytes":10485760,"speed":1572864,"transfers":3,"totalTransfers":8,"checks":12,"totalChecks":14,"errors":1,"elapsedTime":12.5,"eta":4}}""";
        var parsed = RcloneStatisticsReader.Parse(sample)!;
        Assert(parsed.Bytes == 5242880 && parsed.Speed == 1572864 && parsed.EtaSeconds == 4, "parse real rclone stats fields");
        Assert(RcloneStatisticsReader.Parse("old plain text log") is null, "old text logs remain readable without fake stats");
        Assert(RcloneStatisticsReader.Parse("{\"stats\":") is null, "ignore partial JSON");
        Assert(RcloneStatisticsReader.Parse("{\"stats\":{\"eta\":null}}")?.EtaSeconds is null, "unknown ETA");
        Assert(RcloneStatisticsReader.Parse("{\"stats\":null}") is null, "invalid stats value");
        var directory = Path.Combine(Path.GetTempPath(), "BackuperTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var log = Path.Combine(directory, "rclone.log");
        var reader = new RcloneStatisticsReader();
        File.WriteAllText(log, sample[..40]);
        Assert(reader.Read(log) is null, "partial log record deferred");
        File.AppendAllText(log, sample[40..] + "\n");
        Assert(reader.Read(log)?.Bytes == 5242880, "partial record completed on next read");
        Assert(reader.Read(log)?.Bytes == 5242880, "retain latest stats between writes");
        File.WriteAllText(log, "{\"stats\":{\"bytes\":12}}\n");
        Assert(reader.Read(log)?.Bytes == 12, "log truncation resets offset");
        var next = Path.Combine(directory, "next.log");
        File.WriteAllText(next, "new backup without stats\n");
        Assert(reader.Read(next) is null, "new backup resets old stats");
        File.WriteAllText(log, new string('x', 600000) + "\n" + sample + "\n");
        Assert(reader.Read(log)?.Bytes == 5242880, "bounded tail catches up on large logs");
        Assert(BackupStatusWindow.FormatBytes(1572864) == $"{1.5:0.##} MiB", "binary transfer rate formatting");

        File.WriteAllLines(log,
        [
            "legacy log text",
            "null",
            """{"level":"error","msg":"error reading destination directory: lookup storage.test: no such host"}""",
            """{"level":"error","msg":"Attempt 1/2 failed with 1 errors and: lookup storage.test: no such host"}""",
            """{"level":"error","msg":"Failed to copy: failed to open source object: Il file è utilizzato da un altro processo.","object":"Project/.vs/index.vsidx"}""",
            """{"level":"error","msg":"Failed to copy: failed to open source object: The system cannot find the path specified.","object":"Project/build/generated.txt"}""",
            """{"level":"error","msg":"Attempt 2/2 failed with 2 errors and: failed to open source object"}""",
            """{"level":"notice","msg":"Failed to copy with 2 errors: last error was: failed to open source object"}"""
        ]);
        var diagnosis = RcloneFailureDetails.Read(log)!;
        Assert(diagnosis.Contains("another process locked a file") && diagnosis.Contains("Project/.vs/index.vsidx"),
            "localized sharing violation includes a file example");
        Assert(diagnosis.Contains("source file or path was missing") && !diagnosis.Contains("DNS"),
            "failure details reflect the final attempt");
        File.AppendAllText(log, """{"level":"info","msg":"Attempt 3/3 succeeded"}""" + "\n");
        Assert(RcloneFailureDetails.Read(log) is null, "successful retry clears previous errors");

        Application.SetHighDpiMode(HighDpiMode.DpiUnaware);
        Application.EnableVisualStyles();
        using var icon = BackuperIcon.Create();
        using var window = new BackupStatusWindow(icon);
        var snapshot = new BackupDashboard(DateTimeOffset.UtcNow, "InProgress", DateTimeOffset.Now.AddMinutes(-12), null,
            null, parsed, @"C:\Data\ToBackUp", "backup-remote:backups", "1.5Mi", "02:00", 4, 28, 1,
            @"C:\ProgramData\Backuper\Logs\backup_20261212_020000.log") { UseVolumeShadowCopy = true };
        File.WriteAllText(next, JsonSerializer.Serialize(snapshot));
        Assert(BackuperTray.ReadSnapshotAsync(next).GetAwaiter().GetResult() == snapshot, "read the shared dashboard");
        Assert(BackuperTray.ReadSnapshotAsync(Path.Combine(directory, "absent")).GetAwaiter().GetResult() is null,
            "missing snapshot while waiting for the first publish");
        window.UpdateStatus(snapshot, "Running", null);
        window.CreateControl();
        window.Location = new Point(-10000, -10000);
        window.Show();
        Application.DoEvents();
        window.PerformLayout();
        if (args.Length > 0)
            SavePreview(window, args[0]);
        var values = Descendants(window).OfType<Label>().ToArray();
        Assert(values.Any(x => x.Text.Contains("Mbps")), "live bandwidth during transfer");
        var serviceLabel = values.Single(x => x.Text == "Service running");
        Assert(serviceLabel.Parent == values.Single(x => x.Text == "Backup in progress").Parent,
            "service status sits inside the backup overview");
        Assert(!values.Any(x => x.Text == "Backuper"), "window title supplies the application name");
        var footer = window.Controls.OfType<TableLayoutPanel>().Single(x => x.Dock == DockStyle.Bottom);
        Assert(Descendants(footer).OfType<Label>().Any(x => x.Text == "Source mode · VSS snapshot"),
            "footer shows the configured source mode");
        var copyLog = footer.Controls.OfType<Button>().Single();
        Assert(copyLog.Visible && copyLog.Text == "Copy log path", "footer provides a log path action");
        window.UpdateStatus(snapshot with { Statistics = null, LogFile = null }, "Running", null);
        Assert(values.Any(x => x.Text == "Preparing VSS snapshot…") && !copyLog.Visible, "VSS startup has its own status");
        window.UpdateStatus(snapshot, "Unavailable", null);
        Assert(values.Any(x => x.Text == "Service reporting"), "fresh snapshot when service query is unavailable");
        window.UpdateStatus(snapshot with { UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-2) }, "Stopped", null);
        Assert(values.Any(x => x.Text == "No active transfer"), "stopped service never reports live bandwidth");
        Assert(values.Any(x => x.Text.Contains("Stale snapshot")), "stale snapshot is disclosed");
        window.SetNotice("Permission request cancelled.");
        window.UpdateStatus(snapshot with { Status = "Failed", Error = diagnosis, CompletedAt = DateTimeOffset.Now }, "Running", null);
        Assert(values.Any(x => x.Text == "Permission request cancelled." && x.Visible), "command failure survives polling");
        var error = Descendants(window).OfType<TextBox>().Single(x => x.AccessibleName == "Diagnostic details");
        Assert(error.Visible && error.ReadOnly && error.Multiline && error.ScrollBars == ScrollBars.Vertical
            && error.Text == diagnosis.ReplaceLineEndings(), "full failure details can be read and copied");
        window.SetNotice(null);
        Application.DoEvents();
        Assert(((Panel)window.Controls[0]).AutoScrollPosition.Y == 0, "new failure doesn't scroll past the header");
        if (args.Length > 1)
            SavePreview(window, args[1]);
        window.Size = window.MinimumSize;
        Application.DoEvents();
        var viewport = (Panel)window.Controls[0];
        Assert(viewport.VerticalScroll.Visible && !viewport.HorizontalScroll.Visible,
            "compact dashboard keeps details reachable without horizontal scrolling");
        window.UpdateStatus(null, "Not installed", null);
        Assert(values.Any(x => x.Text == "Service not installed"), "missing service state");
        Assert(!copyLog.Visible, "log action is hidden until a run has a log path");
        File.Delete(log); File.Delete(next); Directory.Delete(directory);
        Console.WriteLine("PASS: rclone statistics and failure details, snapshot reading, and dashboard states.");
    }

    private static IEnumerable<Control> Descendants(Control parent) =>
        parent.Controls.Cast<Control>().SelectMany(child => new[] { child }.Concat(Descendants(child)));

    private static void SavePreview(Form window, string path)
    {
        window.PerformLayout();
        Application.DoEvents();
        using var bitmap = new Bitmap(window.Width, window.Height);
        window.DrawToBitmap(bitmap, new Rectangle(0, 0, window.Width, window.Height));
        bitmap.Save(Path.GetFullPath(path));
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("Failed: " + message);
    }
}
