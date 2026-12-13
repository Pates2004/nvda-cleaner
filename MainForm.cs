using System.Windows.Forms.Automation;

namespace TrashCleaner;

internal sealed class MainForm : Form
{
    private readonly ToolStripMenuItem notesItem = new("&Ostatnie uwagi");
    private readonly ToolStripMenuItem errorLogItem = new("Otwórz &dziennik czyszczenia");
    private readonly ToolStripMenuItem updateItem = new("&Sprawdź aktualizacje…");
    private string lastNotes = "";
    private readonly System.Windows.Forms.Timer updateTimer = new();
    private Task<ReleasePackage?>? updateLookup;
    private string? announcedUpdate;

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
    private readonly Button scanButton = new() { AutoSize = true, Text = "&Sprawdź ponownie", TabIndex = 2 };
    private readonly Button interactiveButton = new() { AutoSize = true, Text = "Czyszczenie &interaktywne…", TabIndex = 1 };
    private readonly Button settingsButton = new() { AutoSize = true, Text = "U&stawienia…", TabIndex = 3 };
    private readonly Button closeButton = new() { AutoSize = true, Text = "&Zamknij", TabIndex = 4 };
    private readonly Func<CleanupSelection, IEnumerable<CleanupLocation>> resolveLocations;
    private readonly string? preferencesPath;
    private readonly Func<string> reportDirectory;
    private CleanupSelection selectedTargets;
    private ScanResult? currentScan;
    private string? settingsError;
    private bool cleaning;
    private bool updating;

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
        buttons.Controls.AddRange([cleanButton, interactiveButton, scanButton, settingsButton, closeButton]);
        layout.Controls.Add(buttons, 0, 3);
        Controls.Add(layout);
        MenuStrip menu = new();
        ToolStripMenuItem tools = new("&Narzędzia");
        tools.DropDownItems.AddRange([notesItem, errorLogItem, updateItem]);
        menu.Items.Add(tools);
        Controls.Add(menu);
        MainMenuStrip = menu;
        notesItem.Click += (_, _) => ShowNotes();
        errorLogItem.Click += (_, _) => OpenErrorLog();
        updateItem.Click += async (_, _) => await CheckForUpdates(this);
        updateTimer.Tick += async (_, _) => await CheckAutomatically();
        FormClosed += (_, _) => updateTimer.Dispose();
        notesItem.Enabled = false;

        CancelButton = closeButton;
        ActiveControl = closeButton;
        cleanButton.Enabled = false;
        scanButton.Enabled = false;
        interactiveButton.Enabled = false;
        settingsButton.Click += async (_, _) => await ChangeSettings();
        interactiveButton.Click += async (_, _) => await StartInteractive();
        cleanButton.Click += async (_, _) => await ConfirmAndClean();
        scanButton.Click += async (_, _) => await Scan();
        closeButton.Click += (_, _) => Close();
        Shown += async (_, _) =>
        {
            ConfigureUpdateTimer();
            await Scan();
        };
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if ((cleaning || updating) && e.CloseReason == CloseReason.UserClosing)
            e.Cancel = true;
    }

    private async Task Scan(CleanupResult? cleanup = null, string? reportStatus = null, Issues? cleanupScanIssues = null)
    {
        currentScan = null;
        SetBusy(true);
        ShowReport("Sprawdzanie wybranych miejsc czyszczenia…");
        try
        {
            currentScan = await Task.Run(() => Cleaner.ScanLocations(resolveLocations(selectedTargets)));
            if (!IsDisposed)
            {
                string text = ReportText.Create(currentScan, cleanup, cleanupScanIssues);
                string totals = ReportText.Summary(currentScan, cleanup, cleanupScanIssues);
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
                string result = cleanup is null ? "" : ReportText.Cleanup(cleanup, cleanupScanIssues) + Environment.NewLine;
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

        bool repairPermissions = selectedTargets.RepairPermissions
            && scan.Drives.Any(plan => plan.Removable.HasEntries && plan.Location.AllowsPermissionRepair);
        string confirmation = ReportText.Confirmation(scan);
        if (repairPermissions)
            confirmation += Environment.NewLine + "Przy odmowie dostępu program może tymczasowo zdjąć zakaz usuwania z Twoich plików.";
        DialogResult answer = MessageBox.Show(this, confirmation, "Potwierdzenie czyszczenia",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
            return;

        await RunCleanupOperation(() => CleanPlannedLocations(scan, repairPermissions));
    }

    private async Task StartInteractive()
    {
        if (settingsError is not null)
            return;

        await RunCleanupOperation(async () =>
        {
            ShowReport("Skanowanie miejsc do czyszczenia interaktywnego…");
            CleanupSelection selection = CleanupTargets.ForInteractive(selectedTargets);
            ScanResult scan = await Task.Run(() => Cleaner.ScanLocations(resolveLocations(selection)));
            if (IsDisposed)
                return;

            ShowReport(ReportText.Summary(scan), ReportText.Create(scan, cleanup: null));
            using InteractiveCleanupForm dialog = new(scan, selection.RepairPermissions);
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                ScanResult picked = dialog.Selection;
                if (picked.Drives.Count > 0)
                    await CleanPlannedLocations(picked, selection.RepairPermissions);
            }
            else
                await Scan();
        });
    }

    private async Task RunCleanupOperation(Func<Task> action)
    {
        cleaning = true;
        SetBusy(true);
        try
        {
            await action();
        }
        catch (Exception error)
        {
            if (!IsDisposed)
            {
                currentScan = null;
                string message = $"Nie udało się dokończyć czyszczenia. {error.Message}";
                ShowReport(message);
                Announce(message);
            }
        }
        finally
        {
            cleaning = false;
            if (!IsDisposed)
                SetBusy(false);
        }
    }

    private async Task CleanPlannedLocations(ScanResult scan, bool repairPermissions)
    {
        ShowReport("Usuwanie zawartości katalogów…");
        CleanupReporting options = selectedTargets.Reporting;
        CleanupResult cleanup = await Clean(scan, options.IsEnabled, repairPermissions);
        lastNotes = ReportText.Notes(scan.Issues, cleanup.Issues);
        notesItem.Enabled = lastNotes.Length > 0;
        DateTimeOffset completedAt = DateTimeOffset.Now;
        CleanupIssueLog issueLog = new(lastNotes, reportDirectory, "Aplikacja Windows", completedAt);
        if (options.LogErrors && issueLog.CanSave)
            await Task.Run(issueLog.Save);
        string? reportStatus = !IsDisposed && options.IsEnabled
            ? await FinishReporting(cleanup, scan.Issues, options, completedAt) : null;
        if (!IsDisposed && options.AskToSaveLog && issueLog.CanSave)
            await PromptToSaveIssueLog(cleanup, scan.Issues, issueLog);
        if (!IsDisposed)
        {
            string status = string.Join(Environment.NewLine, new[] { reportStatus, issueLog.Status }.OfType<string>());
            await Scan(cleanup, status.Length == 0 ? null : status, scan.Issues);
        }
    }

    private static async Task<CleanupResult> Clean(ScanResult scan, bool includeDetails, bool repairPermissions)
    {
        try
        {
            return await Task.Run(() => includeDetails ? Cleaner.CleanWithDetails(scan, repairPermissions) : Cleaner.Clean(scan, repairPermissions));
        }
        catch (Exception error)
        {
            Issues issues = new();
            issues.Add("Czyszczenie przerwane", error);
            return new([], issues);
        }
    }

    private async Task<string?> FinishReporting(CleanupResult cleanup, Issues scanIssues, CleanupReporting options,
        DateTimeOffset completedAt)
    {
        string message = ReportText.CleanupAnnouncement(cleanup, scanIssues);
        ShowReport(message, ReportText.Cleanup(cleanup, scanIssues));
        CleanupReport result = new(cleanup, scanIssues, reportDirectory(), completedAt);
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

    private async Task PromptToSaveIssueLog(CleanupResult cleanup, Issues scanIssues, CleanupIssueLog issueLog)
    {
        string message = ReportText.CleanupAnnouncement(cleanup, scanIssues);
        ShowReport(message, ReportText.Cleanup(cleanup, scanIssues));
        TaskDialogButton decline = new("&Nie zapisuj");
        TaskDialogButton save = new("Zapisz &dziennik");
        TaskDialogPage page = new()
        {
            Caption = "Zapis dziennika błędów",
            Text = message + Environment.NewLine + Environment.NewLine + "Czy zapisać uwagi w dzienniku błędów w Dokumentach?",
            Icon = TaskDialogIcon.Information,
            AllowCancel = true,
            DefaultButton = decline,
            Buttons = { decline, save }
        };
        if (issueLog.Status is string failure)
            page.Text += Environment.NewLine + failure;
        if (TaskDialog.ShowDialog(this, page) == save)
            await Task.Run(issueLog.Save);
    }

    private void ConfigureUpdateTimer()
    {
        updateTimer.Stop();
        if (selectedTargets.UpdateIntervalHours > 0)
        {
            updateTimer.Interval = checked(selectedTargets.UpdateIntervalHours * 3600000);
            updateTimer.Start();
        }
    }

    private async Task<ReleasePackage?> FindUpdate()
    {
        Task<ReleasePackage?> lookup = updateLookup ??= ReleaseUpdate.CheckAsync(addon: false);
        try
        {
            return await lookup;
        }
        finally
        {
            if (ReferenceEquals(lookup, updateLookup))
                updateLookup = null;
        }
    }

    private async Task CheckAutomatically()
    {
        if (updating || updateLookup is not null)
            return;

        try
        {
            ReleasePackage? release = await FindUpdate();
            if (!IsDisposed && !updating && release is not null && announcedUpdate != release.Version)
            {
                announcedUpdate = release.Version;
                updateItem.Text = $"&Sprawdź aktualizacje… (dostępna wersja {release.Version})";
                Announce($"Dostępna jest aktualizacja Trash cleaner {release.Version}.");
            }
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.WriteLine(error);
        }
    }

    private async Task CheckForUpdates(IWin32Window owner)
    {
        if (updating)
            return;
        updating = true;
        SetBusy(true);
        bool restart = false;
        try
        {
            ReleasePackage? release = await FindUpdate();
            if (release is null)
            {
                MessageBox.Show(owner, $"Masz aktualną wersję {ReleaseUpdate.CurrentVersion}.", "Aktualizacja Trash cleaner");
                return;
            }

            string prompt = $"Dostępna jest wersja {release.Version}. Obecna wersja to {ReleaseUpdate.CurrentVersion}. "
                + "Czy pobrać i zainstalować aktualizację? Program uruchomi się ponownie.";
            if (MessageBox.Show(owner, prompt, "Aktualizacja Trash cleaner", MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            Announce($"Pobieranie aktualizacji {release.Version}.");
            await Task.Run(() => DesktopUpdate.PrepareAsync(AppContext.BaseDirectory, release));
            DesktopUpdate.StartWorker(AppContext.BaseDirectory);
            restart = true;
        }
        catch (Exception error)
        {
            MessageBox.Show(owner, $"Nie udało się zaktualizować Trash cleaner. {error.Message}", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            updating = false;
            SetBusy(false);
            if (restart)
            {
                if (owner is CleanupSettingsForm settings)
                {
                    settings.DialogResult = DialogResult.Cancel;
                    BeginInvoke(new Action(Close));
                }
                else
                    Close();
            }
        }
    }

    private void ShowNotes()
    {
        using Form dialog = new()
        {
            Text = "Ostatnie uwagi z czyszczenia", StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(640, 380)
        };
        TextBox details = new()
        {
            AccessibleName = "Uwagi z czyszczenia", ReadOnly = true, Multiline = true,
            ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Text = lastNotes, TabIndex = 0
        };
        Button close = new() { Text = "&Zamknij", Dock = DockStyle.Bottom, DialogResult = DialogResult.OK, TabIndex = 1 };
        dialog.Controls.Add(details);
        dialog.Controls.Add(close);
        dialog.CancelButton = close;
        dialog.ActiveControl = details;
        details.Select(0, 0);
        dialog.ShowDialog(this);
    }

    private void OpenErrorLog()
    {
        try
        {
            string path = CleanupIssueLog.FilePath(reportDirectory());
            if (!File.Exists(path))
            {
                MessageBox.Show(this, "W Dokumentach nie ma jeszcze dziennika czyszczenia.", Text);
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"))
                { ArgumentList = { path } });
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"Nie udało się otworzyć dziennika. {error.Message}", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void SetBusy(bool busy)
    {
        report.UseWaitCursor = busy;
        scanButton.Enabled = !busy;
        settingsButton.Enabled = !busy;
        interactiveButton.Enabled = !busy && settingsError is null;
        updateItem.Enabled = !busy;
        cleanButton.Enabled = !busy && currentScan is not null && ReportText.Removable(currentScan).HasEntries;
        closeButton.Enabled = !cleaning && !updating;
    }

    private async Task ChangeSettings()
    {
        using CleanupSettingsForm settings = new(selectedTargets, CheckForUpdates);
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

        bool intervalChanged = selected.UpdateIntervalHours != selectedTargets.UpdateIntervalHours;
        selectedTargets = selected;
        if (intervalChanged)
            ConfigureUpdateTimer();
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
