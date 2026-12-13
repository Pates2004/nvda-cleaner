using System.Windows.Forms.Automation;

namespace TrashCleaner;

internal sealed class MainForm : Form
{
    private readonly Label summary = new() { AutoSize = true, AccessibleRole = AccessibleRole.StaticText };
    private readonly TextBox report = new()
    {
        AccessibleName = "Raport",
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        TabIndex = 2
    };

    private readonly Button cleanButton = new() { AutoSize = true, Text = "&Usuń zawartość…", TabIndex = 0 };
    private readonly Button scanButton = new() { AutoSize = true, Text = "&Sprawdź ponownie", TabIndex = 1 };
    private readonly Button settingsButton = new() { AutoSize = true, Text = "U&stawienia…", TabIndex = 2 };
    private readonly Button closeButton = new() { AutoSize = true, Text = "&Zamknij", TabIndex = 3 };
    private readonly Func<CleanupSelection, IEnumerable<CleanupLocation>> resolveLocations;
    private readonly string? preferencesPath;
    private readonly Func<string> reportDirectory;
    private CleanupSelection selectedTargets;
    private ScanResult? currentScan;
    private string? settingsError;
    private bool cleaning;

    public MainForm() : this(CleanupTargets.Resolve, CleanupPreferences.FilePath, CleanupReport.DocumentsPath)
    {
    }

    internal MainForm(Func<IEnumerable<string>> readyDrives, string preferencesPath, Func<string> reportDirectory)
        : this(selected => selected.Targets.Contains("trash")
            || CleanupTargets.FactoryOptions().Any(option => option.Categories.Contains("trash") && selected.Targets.Contains(option.Id))
            ? CleanupTargets.TrashOnDrives(readyDrives()) : [], preferencesPath, reportDirectory)
    {
    }

    internal MainForm(Func<CleanupSelection, IEnumerable<CleanupLocation>> resolveLocations, string? preferencesPath,
        Func<string> reportDirectory)
    {
        this.resolveLocations = resolveLocations;
        this.preferencesPath = preferencesPath;
        this.reportDirectory = reportDirectory;
        try
        {
            selectedTargets = preferencesPath is null ? CleanupPreferences.Defaults() : CleanupPreferences.Load(preferencesPath);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Text.Json.JsonException)
        {
            selectedTargets = new(new HashSet<string>(StringComparer.Ordinal), CleanupTargets.DefaultAgeDays);
            settingsError = $"Nie udało się odczytać ustawień. {error.Message}";
        }
        Text = "Trash cleaner";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(740, 450);
        MinimumSize = new Size(465, 310);
        AutoScaleMode = AutoScaleMode.Dpi;

        TableLayoutPanel layout = new()
        {
            ColumnCount = 1,
            RowCount = 4,
            Dock = DockStyle.Fill,
            Padding = new Padding(12)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(summary, 0, 0);
        layout.Controls.Add(new Label { AutoSize = true, Text = "Szczegóły &raportu", TabIndex = 1 }, 0, 1);
        layout.Controls.Add(report, 0, 2);
        layout.SizeChanged += (_, _) =>
            summary.MaximumSize = new Size(Math.Max(1, layout.ClientSize.Width - layout.Padding.Horizontal - summary.Margin.Horizontal), 0);
        FlowLayoutPanel buttons = new() { AutoSize = true, Dock = DockStyle.Fill, TabIndex = 3 };
        buttons.Controls.AddRange([cleanButton, scanButton, settingsButton, closeButton]);
        layout.Controls.Add(buttons, 0, 3);
        Controls.Add(layout);

        CancelButton = closeButton;
        ActiveControl = closeButton;
        cleanButton.Enabled = false;
        scanButton.Enabled = false;
        settingsButton.Click += async (_, _) => await ChangeSettings();
        cleanButton.Click += async (_, _) => await ConfirmAndClean();
        scanButton.Click += async (_, _) => await Scan();
        closeButton.Click += (_, _) => Close();
        Shown += async (_, _) => await Scan();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (cleaning && e.CloseReason == CloseReason.UserClosing)
            e.Cancel = true;
    }

    private async Task Scan(CleanupResult? cleanup = null, string? reportStatus = null)
    {
        currentScan = null;
        SetBusy(true);
        ShowReport("Sprawdzanie wybranych miejsc czyszczenia…");
        try
        {
            currentScan = await Task.Run(() => Cleaner.ScanLocations(resolveLocations(selectedTargets)));
            if (!IsDisposed)
            {
                string text = ReportText.Create(currentScan, cleanup);
                string totals = ReportText.Summary(currentScan, cleanup);
                if (reportStatus is not null)
                {
                    text += Environment.NewLine + Environment.NewLine + reportStatus;
                    totals += Environment.NewLine + reportStatus;
                }
                ShowReport(settingsError is null ? totals : settingsError + Environment.NewLine + totals, text);
                Announce(summary.Text);
            }
        }
        catch (Exception error)
        {
            if (!IsDisposed)
            {
                string result = cleanup is null ? "" : ReportText.Cleanup(cleanup) + Environment.NewLine;
                string message = $"Sprawdzanie nie powiodło się. {error.Message}";
                if (reportStatus is not null)
                    message += Environment.NewLine + reportStatus;
                ShowReport(message, result);
                Announce(message);
            }
        }
        finally
        {
            if (!IsDisposed)
                SetBusy(false);
        }
    }

    private async Task ConfirmAndClean()
    {
        if (currentScan is not ScanResult scan)
            return;

        Counts removable = ReportText.Removable(scan);
        if (!removable.HasEntries)
            return;

        DialogResult answer = MessageBox.Show(this, ReportText.Confirmation(scan), "Potwierdzenie czyszczenia",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        cleaning = true;
        SetBusy(true);
        ShowReport("Usuwanie zawartości katalogów…");
        try
        {
            CleanupReporting options = selectedTargets.Reporting;
            CleanupResult cleanup = await Clean(scan, options.IsEnabled);
            string? reportStatus = !IsDisposed && options.IsEnabled
                ? await FinishReporting(cleanup, scan.Issues, options) : null;
            if (!IsDisposed)
                await Scan(cleanup, reportStatus);
        }
        finally
        {
            cleaning = false;
            if (!IsDisposed)
                SetBusy(false);
        }
    }

    private static async Task<CleanupResult> Clean(ScanResult scan, bool includeDetails)
    {
        try
        {
            return await Task.Run(() => includeDetails ? Cleaner.CleanWithDetails(scan) : Cleaner.Clean(scan));
        }
        catch (Exception error)
        {
            Issues issues = new();
            issues.Add("Czyszczenie przerwane", error);
            return new([], issues);
        }
    }

    private async Task<string?> FinishReporting(CleanupResult cleanup, Issues scanIssues, CleanupReporting options)
    {
        string message = ReportText.CleanupAnnouncement(cleanup, scanIssues);
        ShowReport(message, ReportText.Cleanup(cleanup, scanIssues));
        CleanupReport result = new(cleanup, scanIssues, reportDirectory(), DateTimeOffset.Now);
        if (options.AutoSave)
            await result.SaveAsync();

        if (options.ShowSummary && !IsDisposed)
        {
            TaskDialogButton ok = TaskDialogButton.OK;
            TaskDialogButton save = new("Zapisz &raport", enabled: result.SavedPath is null);
            TaskDialogPage summaryPage = new()
            {
                Caption = "Podsumowanie czyszczenia",
                Text = result.Status is null ? message : message + Environment.NewLine + Environment.NewLine + result.Status,
                Icon = TaskDialogIcon.Information,
                AllowCancel = true,
                DefaultButton = ok,
                Buttons = { ok, save }
            };
            if (TaskDialog.ShowDialog(this, summaryPage) == save)
                await result.SaveAsync();
        }

        if (options.AskToSave && !IsDisposed && result.SavedPath is null
            && MessageBox.Show(this, "Czy zapisać raport z czyszczenia w Dokumentach?", "Zapis raportu",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
            await result.SaveAsync();
        return result.Status;
    }

    private void SetBusy(bool busy)
    {
        report.UseWaitCursor = busy;
        scanButton.Enabled = !busy;
        settingsButton.Enabled = !busy;
        cleanButton.Enabled = !busy && currentScan is not null && ReportText.Removable(currentScan).HasEntries;
        closeButton.Enabled = !cleaning;
    }

    private async Task ChangeSettings()
    {
        using CleanupSettingsForm settings = new(selectedTargets);
        if (settings.ShowDialog(this) != DialogResult.OK)
            return;

        CleanupSelection selected = settings.Selected;
        try
        {
            if (preferencesPath is not null)
                CleanupPreferences.Save(preferencesPath, selected);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Nie udało się zapisać ustawień. {error.Message}", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        selectedTargets = selected;
        settingsError = null;
        await Scan();
    }

    private void ShowReport(string summaryText, string details = "")
    {
        summary.Text = summaryText;
        report.Text = details;
        report.Select(0, 0);
        report.ScrollToCaret();
    }

    private void Announce(string text)
    {
        AccessibilityObject.RaiseAutomationNotification(
            AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.MostRecent, text);
    }
}
