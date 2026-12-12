using System.Runtime.InteropServices;
using Backuper.Models;

namespace Backuper.Desktop;

/// <summary>Displays the backup service's settings, recent results, and transfer progress.</summary>
public sealed class BackupStatusWindow : Form
{
    private static readonly Color Canvas = Color.FromArgb(239, 244, 246);
    private static readonly Color Ink = Color.FromArgb(21, 40, 50);
    private static readonly Color Muted = Color.FromArgb(67, 87, 100);
    private static readonly Color Accent = Color.FromArgb(0, 112, 99);
    private static readonly Color Warning = Color.FromArgb(142, 71, 13);
    private static readonly Color Failure = Color.FromArgb(157, 41, 46);
    private static readonly Color Track = Color.FromArgb(221, 231, 234);
    private readonly Label serviceStatus = new();
    private readonly Label state = new();
    private readonly Label runTime = new();
    private readonly Label transferred = new();
    private readonly Label speed = new();
    private readonly Label timing = new();
    private readonly Label files = new();
    private readonly Label checks = new();
    private readonly Label errorCount = new();
    private readonly Label history = new();
    private readonly Label schedule = new();
    private readonly Label connection = new();
    private readonly Label sourceMode = new();
    private readonly Label actionNotice = new();
    private readonly Label diagnosticTitle = new();
    private readonly TextBox source = new();
    private readonly TextBox destination = new();
    private readonly TextBox diagnostic = new();
    private readonly Button copyLog = new();
    private readonly Panel progress = new();
    private readonly Panel viewport;
    private readonly TableLayoutPanel layout;
    private readonly TableLayoutPanel diagnostics;
    private string? logPath;
    private double fraction;

    /// <summary>Builds the read-only status window.</summary>
    /// <param name="icon">Application icon owned by the tray context.</param>
    public BackupStatusWindow(Icon icon)
    {
        Text = "Backuper";
        Icon = icon;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(550, 632);
        MinimumSize = new Size(420, 320);
        Font = new Font("Segoe UI", 10);
        BackColor = Canvas;
        ForeColor = Ink;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;

        viewport = new DashboardViewport { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(18, 14, 18, 4) };
        Controls.Add(viewport);
        layout = Stack();
        viewport.Controls.Add(layout);

        AddLabel(layout, actionNotice, Warning, bottom: 8);

        var overview = Card();
        AddLabel(overview, state, Ink, 21, FontStyle.Bold);
        AddLabel(overview, serviceStatus, Accent, 9, FontStyle.Bold, bottom: 3);
        AddLabel(overview, runTime, Muted, bottom: 12);
        AddLabel(overview, transferred, Ink, 12, FontStyle.Bold);
        progress.Dock = DockStyle.Top;
        progress.Height = 6;
        progress.Margin = new Padding(0, 8, 0, 0);
        progress.Paint += (_, e) =>
        {
            e.Graphics.Clear(Track);
            using var brush = new SolidBrush(Accent);
            e.Graphics.FillRectangle(brush, 0, 0, (int)Math.Round(progress.Width * fraction), progress.Height);
        };
        overview.Controls.Add(progress);
        layout.Controls.Add(overview);

        diagnostics = Card();
        AddLabel(diagnostics, diagnosticTitle, Failure, 12, FontStyle.Bold, bottom: 6);
        AddReadOnlyText(diagnostics, diagnostic, "Diagnostic details", multiline: true);
        layout.Controls.Add(diagnostics);

        var metrics = Card();
        var grid = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top,
            ColumnCount = 2, RowCount = 3, Margin = Padding.Empty
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        AddMetric(grid, 0, 0, "Transfer speed", speed);
        AddMetric(grid, 1, 0, "Elapsed · ETA", timing);
        AddMetric(grid, 0, 1, "Files copied", files);
        AddMetric(grid, 1, 1, "Files checked", checks);
        AddMetric(grid, 0, 2, "Transfer errors", errorCount);
        AddMetric(grid, 1, 2, "Backup history", history);
        metrics.Controls.Add(grid);
        layout.Controls.Add(metrics);

        var settings = Card();
        AddLabel(settings, new Label { Text = "Backup settings" }, Ink, 12, FontStyle.Bold, bottom: 4);
        AddLabel(settings, schedule, Muted, bottom: 8);
        AddLabel(settings, new Label { Text = "Source" }, Muted, 9);
        AddReadOnlyText(settings, source, "Source");
        AddLabel(settings, new Label { Text = "Destination" }, Muted, 9);
        AddReadOnlyText(settings, destination, "Destination");
        layout.Controls.Add(settings);

        var footer = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Track,
            Dock = DockStyle.Bottom, Padding = new Padding(18, 8, 18, 8), ColumnCount = 2, RowCount = 1
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var footerText = Stack();
        footerText.Margin = Padding.Empty;
        AddLabel(footerText, sourceMode, Ink, 9, FontStyle.Bold, bottom: 2);
        AddLabel(footerText, connection, Muted, 9);
        footer.Controls.Add(footerText, 0, 0);
        copyLog.Text = "Copy log path";
        copyLog.AutoSize = true;
        copyLog.Anchor = AnchorStyles.Right;
        copyLog.Margin = new Padding(8, 0, 0, 0);
        copyLog.FlatStyle = FlatStyle.Flat;
        copyLog.FlatAppearance.BorderColor = Muted;
        copyLog.BackColor = Color.White;
        copyLog.Click += (_, _) => CopyLogPath();
        footer.Controls.Add(copyLog, 1, 0);
        Controls.Add(footer);

        UpdateStatus(null, "Checking", null);
        SetNotice(null);
        ActiveControl = viewport;
        FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            Hide();
        };
    }

    private static TableLayoutPanel Stack() => new()
    {
        Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1
    };

    private static TableLayoutPanel Card()
    {
        var panel = Stack();
        panel.BackColor = Color.White;
        panel.Padding = new Padding(14, 11, 14, 11);
        panel.Margin = new Padding(0, 0, 0, 10);
        return panel;
    }

    private static void AddLabel(TableLayoutPanel layout, Label label, Color color,
        float size = 10, FontStyle style = FontStyle.Regular, int bottom = 0)
    {
        label.AutoSize = true;
        label.UseMnemonic = false;
        label.ForeColor = color;
        label.Font = new Font("Segoe UI", size, style);
        label.Margin = new Padding(0, 0, 0, bottom);
        layout.Controls.Add(label);
    }

    private static void AddMetric(TableLayoutPanel grid, int column, int row, string caption, Label value)
    {
        var cell = Stack();
        cell.Margin = new Padding(0, 0, 6, row == 2 ? 0 : 7);
        AddLabel(cell, new Label { Text = caption }, Muted, 9);
        AddLabel(cell, value, Ink, 10, FontStyle.Bold);
        grid.Controls.Add(cell, column, row);
    }

    private static void AddReadOnlyText(TableLayoutPanel layout, TextBox field, string name, bool multiline = false)
    {
        field.AccessibleName = name;
        field.ReadOnly = true;
        field.BackColor = Canvas;
        field.ForeColor = Ink;
        field.BorderStyle = BorderStyle.FixedSingle;
        field.Dock = DockStyle.Top;
        field.Margin = new Padding(0, 2, 0, 4);
        field.Multiline = multiline;
        if (multiline)
        {
            field.ScrollBars = ScrollBars.Vertical;
            field.Height = 86;
        }
        layout.Controls.Add(field);
    }

    /// <summary>Shows and activates the window near the taskbar on the screen containing the pointer.</summary>
    public void ShowAtTray()
    {
        if (!Visible)
        {
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(Math.Max(area.Left, area.Right - Width - 12),
                Math.Max(area.Top, area.Bottom - Height - 12));
            Show();
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);
            Location = new Point(Math.Max(area.Left, area.Right - Width - 12),
                Math.Max(area.Top, area.Bottom - Height - 12));
        }
        Activate();
    }

    /// <summary>Shows or clears a tray command message independently of the latest backup.</summary>
    /// <param name="text">Message to display, or null to clear it.</param>
    public void SetNotice(string? text)
    {
        actionNotice.Text = text ?? "";
        actionNotice.Visible = text is not null;
    }

    /// <summary>Refreshes the dashboard and displays live transfer rates only while the service is reporting.</summary>
    /// <param name="data">Latest service snapshot, or null before one is available.</param>
    /// <param name="service">Windows service status or a service-query fallback label.</param>
    /// <param name="error">Optional dashboard read error.</param>
    public void UpdateStatus(BackupDashboard? data, string service, string? error)
    {
        var viewportPosition = viewport.AutoScrollPosition;
        layout.SuspendLayout();
        try
        {
            var stale = data is not null && DateTimeOffset.UtcNow - data.UpdatedAt > TimeSpan.FromSeconds(15);
            var reporting = service == "Running" || service == "Unavailable" && data is not null && !stale && error is null;
            var running = reporting && !stale && error is null && data?.Status == BackupStatus.InProgress;
            serviceStatus.Text = service switch
            {
                "Running" when stale => "Service status is stale",
                "Running" => "Service running",
                "Unavailable" when reporting => "Service reporting",
                "Not installed" => "Service not installed",
                "Checking" => "Checking service",
                "StopPending" => "Service stopping",
                "StartPending" => "Service starting",
                "PausePending" => "Service pausing",
                "ContinuePending" => "Service resuming",
                _ => $"Service {service.ToLowerInvariant()}"
            };
            serviceStatus.ForeColor = reporting && !stale ? Accent : Muted;

            state.Text = data?.Status switch
            {
                BackupStatus.InProgress when running => "Backup in progress",
                BackupStatus.InProgress => "Last backup reported active",
                BackupStatus.Succeeded => "Backup completed",
                BackupStatus.Failed => "Backup failed",
                BackupStatus.Interrupted => "Backup interrupted",
                _ when reporting && !stale && data is not null => "Ready for next backup",
                _ => "Waiting for backup status"
            };
            state.ForeColor = data?.Status switch
            {
                BackupStatus.Failed => Failure,
                BackupStatus.Interrupted => Warning,
                BackupStatus.Succeeded => Accent,
                _ => Ink
            };
            runTime.Text = data?.CompletedAt is { } completed ? $"Finished {completed.ToLocalTime():g}" :
                data?.StartedAt is { } started ? $"Started {started.ToLocalTime():g}" :
                data is null ? "Run details unavailable" : "No backup run recorded";
            connection.Text = data is null ? "Waiting for service data" :
                $"{(stale ? "Stale snapshot · last update" : "Status updated")} {data.UpdatedAt.ToLocalTime():g}";
            sourceMode.Text = data?.UseVolumeShadowCopy switch
            {
                true => "Source mode · VSS snapshot",
                false => "Source mode · Live files",
                null => "Source mode unavailable"
            };

            var stats = data?.Statistics;
            var progressFraction = stats is { TotalBytes: > 0 } ? Math.Clamp((double)stats.Bytes / stats.TotalBytes, 0, 1) : 0;
            if (fraction != progressFraction)
            {
                fraction = progressFraction;
                progress.Invalidate();
            }
            transferred.Text = stats switch
            {
                { TotalBytes: > 0 } => $"{FormatBytes(stats.Bytes)} of {FormatBytes(stats.TotalBytes)}  ·  {fraction:P0}",
                { Bytes: > 0 } => $"{FormatBytes(stats.Bytes)} copied",
                _ when running && data?.UseVolumeShadowCopy == true && data.LogFile is null => "Preparing VSS snapshot…",
                _ when running => "Scanning for changes…",
                _ when stats is not null && data?.Status == BackupStatus.Succeeded => "No data needed copying",
                _ => "Transfer totals unavailable"
            };
            speed.Text = running && stats is { Speed: > 0 }
                ? $"{FormatBytes(stats.Speed)}/s  ·  {stats.Speed * 8 / 1_000_000:0.##} Mbps"
                : running ? "Waiting for transfer" : "No active transfer";
            var elapsed = stats is not null ? Duration(stats.ElapsedSeconds) : "—";
            var eta = running && stats?.EtaSeconds is double seconds ? Duration(seconds) : "—";
            timing.Text = $"{elapsed}  ·  {eta}";
            files.Text = stats is null ? "—" : $"{stats.Transfers:N0} / {stats.TotalTransfers:N0}";
            checks.Text = stats is null ? "—" : $"{stats.Checks:N0} / {stats.TotalChecks:N0}";
            errorCount.Text = stats?.Errors.ToString("N0") ?? "—";
            errorCount.ForeColor = stats is { Errors: > 0 } ? Failure : Ink;
            history.Text = data is null ? "—" : $"{data.SuccessfulRuns:N0} passed · {data.FailedRuns:N0} failed";
            schedule.Text = data is null ? "Waiting for settings" :
                $"Daily at {data.DailyRunTime}  ·  {data.BandwidthLimit} bandwidth limit  ·  {data.ParallelTransfers} transfers";
            SetText(source, data?.Source);
            SetText(destination, data?.Destination);

            var issue = string.IsNullOrWhiteSpace(data?.Error) ? error :
                error is null ? data.Error : $"{error}\n\n{data.Error}";
            if (issue is null && data?.Status == BackupStatus.Failed)
                issue = "See the backup log for the failure details.";
            diagnostics.Visible = issue is not null;
            diagnosticTitle.Text = data?.Status is BackupStatus.Failed or BackupStatus.Interrupted
                ? "Backup details" : "Status unavailable";
            SetText(diagnostic, issue);
            if (logPath != data?.LogFile)
            {
                logPath = data?.LogFile;
                copyLog.Text = "Copy log path";
            }
            copyLog.Visible = !string.IsNullOrWhiteSpace(logPath);
        }
        finally
        {
            layout.ResumeLayout(true);
            viewport.AutoScrollPosition = new Point(-viewportPosition.X, -viewportPosition.Y);
        }
    }

    private void CopyLogPath()
    {
        if (string.IsNullOrWhiteSpace(logPath)) return;
        try
        {
            Clipboard.SetText(logPath);
            copyLog.Text = "Log path copied";
        }
        catch (ExternalException)
        {
            copyLog.Text = "Retry copy";
        }
    }

    private static void SetText(TextBox field, string? text)
    {
        var value = text ?? "";
        if (field.Multiline) value = value.ReplaceLineEndings();
        if (field.Text != value) field.Text = value;
    }

    /// <summary>Formats a byte quantity using binary units and the current culture.</summary>
    /// <param name="bytes">Nonnegative byte quantity.</param>
    /// <returns>A display value in B, KiB, MiB, GiB, or TiB.</returns>
    public static string FormatBytes(double bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var index = 0;
        while (bytes >= 1024 && index < units.Length - 1) { bytes /= 1024; index++; }
        return $"{bytes:0.##} {units[index]}";
    }

    private static string Duration(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 315360000));
        return time.TotalDays >= 1 ? time.ToString(@"d\d\ hh\:mm\:ss") : time.ToString(@"hh\:mm\:ss");
    }

    private sealed class DashboardViewport : Panel
    {
        public DashboardViewport() => SetStyle(ControlStyles.Selectable, true);
    }
}
