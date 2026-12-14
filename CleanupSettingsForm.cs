using System.Text.Json;
using System.Windows.Forms.Automation;

namespace TrashCleaner;

internal static class CleanupPreferences
{
    private sealed record SavedSelection(string[] Targets, int? MinimumAgeDays, CustomFolder[]? CustomFolders,
        string[]? HiddenTargets, JsonElement? Exclusions, CleanupReporting? Reporting, bool RepairPermissions = false,
        int UpdateIntervalHours = 1, bool RemoveBrokenJunctions = true);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public static string FilePath { get; } = Path.Combine(AppContext.BaseDirectory, "cleanup-settings.json");

    public static CleanupSelection Load(string path)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            if (document.RootElement.ValueKind == JsonValueKind.Array)
                return new(CleanupTargets.Parse(document.RootElement.Deserialize<string[]>()!), CleanupTargets.DefaultAgeDays);

            SavedSelection stored = document.RootElement.Deserialize<SavedSelection>(JsonOptions)
                ?? throw new InvalidDataException("Brak listy miejsc czyszczenia.");
            if (stored.Targets is null)
                throw new InvalidDataException("Brak listy miejsc czyszczenia.");
            CustomFolder[] custom = CleanupTargets.ReadCustomFolders(stored.CustomFolders);
            HashSet<string> hidden = CleanupTargets.Parse(stored.HiddenTargets ?? []);
            HashSet<string> checkedTargets = CleanupTargets.Parse(stored.Targets, custom);
            checkedTargets.ExceptWith(hidden);
            return new(checkedTargets, CleanupTargets.ValidateAge(stored.MinimumAgeDays ?? CleanupTargets.DefaultAgeDays))
            {
                CustomFolders = custom,
                HiddenTargets = hidden,
                Exclusions = ReadExclusions(stored.Exclusions),
                Reporting = stored.Reporting ?? new(),
                RepairPermissions = stored.RepairPermissions,
                RemoveBrokenJunctions = stored.RemoveBrokenJunctions,
                UpdateIntervalHours = UpdateFrequency.Options.Any(option => option.Hours == stored.UpdateIntervalHours)
                    ? stored.UpdateIntervalHours : 1
            };
        }
        catch (FileNotFoundException)
        {
            return Defaults();
        }
    }

    private static ExcludedPath[] ReadExclusions(JsonElement? stored)
    {
        if (stored is null || stored.Value.ValueKind is JsonValueKind.Null)
            return [];
        if (stored.Value.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Nieprawidłowa lista wyjątków.");
        return CleanupExclusions.Read(stored.Value.EnumerateArray().Select(entry => entry.ValueKind switch
        {
            JsonValueKind.String => new ExcludedPath(entry.GetString()!),
            JsonValueKind.Object => entry.Deserialize<ExcludedPath>(JsonOptions)!,
            _ => throw new InvalidDataException("Nieprawidłowy wpis wyjątku.")
        }));
    }

    public static CleanupSelection Defaults() => new(CleanupTargets.Defaults(), CleanupTargets.DefaultAgeDays);

    public static void Save(string path, CleanupSelection selection)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            SavedSelection stored = new([.. selection.Targets.Order(StringComparer.Ordinal)], selection.MinimumAgeDays,
                [.. selection.CustomFolders], [.. selection.HiddenTargets.Order(StringComparer.Ordinal)],
                JsonSerializer.SerializeToElement(selection.Exclusions, JsonOptions), selection.Reporting,
                selection.RepairPermissions, selection.UpdateIntervalHours, selection.RemoveBrokenJunctions);
            File.WriteAllText(temporary, JsonSerializer.Serialize(stored, JsonOptions));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}

internal sealed record UpdateFrequency(int Hours, string Label)
{
    internal static readonly UpdateFrequency[] Options =
    [
        new(0, "Nigdy"), new(1, "Co godzinę"), new(2, "Co 2 godziny"), new(3, "Co 3 godziny"), new(4, "Co 4 godziny"),
        .. Enumerable.Range(5, 8).Select(hours => new UpdateFrequency(hours, $"Co {hours} godzin")),
        new(24, "Co 1 dzień")
    ];
}

internal sealed class CleanupSettingsForm : Form
{
    private readonly List<CustomFolder> custom;
    private readonly HashSet<string> hidden;
    private readonly CleanupTarget[] factory = CleanupTargets.FactoryOptions();
    private readonly HashSet<string> unavailable;
    private ExcludedPath[] exclusions;
    private readonly CheckedListBox targets = new()
    {
        AccessibleName = "Miejsca czyszczenia",
        DisplayMember = nameof(CleanupTarget.Label),
        CheckOnClick = true,
        HorizontalScrollbar = true,
        Size = new Size(635, 225)
    };
    private readonly Button edit = new() { Text = "&Edytuj folder…", AutoSize = true };
    private readonly Button remove = new() { Text = "Usuń &pozycję", AutoSize = true };
    private readonly Button removeAll = new() { Text = "Usuń w&szystkie", AutoSize = true };
    private readonly CheckBox repairPermissions = new()
    {
        Text = "Ponawiaj ręczne usuwanie własnych plików z &blokadą NTFS", AutoSize = true
    };
    private readonly CheckBox removeBrokenJunctions = new()
    {
        Text = "Usuwaj &osierocone dowiązania katalogowe", AutoSize = true
    };
    private readonly ComboBox updateFrequency = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = "Automatyczne sprawdzanie aktualizacji",
        DisplayMember = nameof(UpdateFrequency.Label),
        Width = 160
    };
    private readonly CheckBox showSummary = new() { Text = "Pokaż po&dsumowanie po czyszczeniu", AutoSize = true };
    private readonly CheckBox autoSaveReport = new() { Text = "Zapisuj raport auto&matycznie", AutoSize = true };
    private readonly CheckBox logErrors = new() { Text = "Zapisuj &dziennik błędów w Dokumentach", AutoSize = true };
    private readonly CheckBox askToSaveLog = new() { Text = "Pytaj o zapisanie dziennika &błędów po czyszczeniu", AutoSize = true };
    private readonly CheckBox askToSaveReport = new() { Text = "Pyta&j o zapisanie raportu po czyszczeniu", AutoSize = true };
    private readonly CheckBox includePreservedFolders = new()
    {
        Text = "Uwzględniaj zachowane foldery pierwszego poziomu w &raporcie", AutoSize = true
    };
    private readonly ComboBox age = new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        AccessibleName = "Minimalny wiek plików w Temp i pamięci podręcznej",
        DisplayMember = nameof(CleanupAgeOption.Label),
        Width = 220
    };
    public CleanupSelection Selected => new(
        CheckedTargets(), ((CleanupAgeOption)age.SelectedItem!).Days)
        {
            CustomFolders = custom.ToArray(),
            HiddenTargets = new HashSet<string>(hidden, StringComparer.Ordinal),
            Exclusions = exclusions,
            Reporting = new(showSummary.Checked, autoSaveReport.Checked, askToSaveReport.Checked, logErrors.Checked,
                askToSaveLog.Checked, includePreservedFolders.Checked),
            RepairPermissions = repairPermissions.Checked,
            RemoveBrokenJunctions = removeBrokenJunctions.Checked,
            UpdateIntervalHours = ((UpdateFrequency)updateFrequency.SelectedItem!).Hours
        };

    public CleanupSettingsForm(CleanupSelection selected, Func<IWin32Window, Task> checkForUpdates,
        Action<IWin32Window> showNotes, Action<IWin32Window> openErrorLog, bool hasNotes)
    {
        Text = "Ustawienia Trash cleaner";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimizeBox = false;
        MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        custom = [.. selected.CustomFolders];
        hidden = new HashSet<string>(selected.HiddenTargets, StringComparer.Ordinal);
        exclusions = [.. selected.Exclusions];
        var known = factory.Select(option => option.Id).ToHashSet(StringComparer.Ordinal);
        unavailable = selected.Targets.Where(id => CleanupTargets.IsLocationId(id) && !known.Contains(id))
            .ToHashSet(StringComparer.Ordinal);

        FlowLayoutPanel layout = new()
        {
            AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(12)
        };
        layout.Controls.Add(new Label { Text = "&Miejsca czyszczenia", AutoSize = true });
        layout.Controls.Add(targets);
        targets.SelectedIndexChanged += (_, _) => UpdateActions();
        targets.KeyDown += (_, e) =>
        {
            if (e.KeyData != Keys.Delete)
                return;
            e.SuppressKeyPress = true;
            RemoveSelected();
        };
        RefreshTargets(selected.Targets, 0);

        Button add = new() { Text = "&Dodaj folder…", AutoSize = true };
        Button restore = new() { Text = "Przywróć &fabryczne", AutoSize = true };
        add.Click += (_, _) => EditFolder(null);
        edit.Click += (_, _) => EditFolder(SelectedFolder());
        remove.Click += (_, _) => RemoveSelected();
        removeAll.Click += (_, _) => ReplaceCatalog(restore: false);
        restore.Click += (_, _) => ReplaceCatalog(restore: true);
        layout.Controls.Add(ActionRow(add, edit, remove, removeAll, restore));
        Button exceptions = new() { Text = "W&yjątki…", AutoSize = true };
        exceptions.Click += (_, _) =>
        {
            using ExclusionsForm dialog = new(exclusions);
            if (dialog.ShowDialog(this) == DialogResult.OK)
                exclusions = dialog.Entries;
        };
        layout.Controls.Add(exceptions);

        layout.Controls.Add(new Label { Text = "Minimalny &wiek plików w Temp i pamięci podręcznej", AutoSize = true });
        age.Items.AddRange(CleanupTargets.AgeOptions);
        age.SelectedItem = CleanupTargets.AgeOptions.Single(option => option.Days == selected.MinimumAgeDays);
        layout.Controls.Add(age);

        showSummary.Checked = selected.Reporting.ShowSummary;
        autoSaveReport.Checked = selected.Reporting.AutoSave;
        askToSaveReport.Checked = selected.Reporting.AskToSave;
        includePreservedFolders.Checked = selected.Reporting.IncludePreservedFolders;
        logErrors.Checked = selected.Reporting.LogErrors;
        askToSaveLog.Checked = selected.Reporting.AskToSaveLog;
        repairPermissions.Checked = selected.RepairPermissions;
        removeBrokenJunctions.Checked = selected.RemoveBrokenJunctions;
        layout.Controls.AddRange([includePreservedFolders, showSummary, autoSaveReport, askToSaveReport, logErrors,
            askToSaveLog, repairPermissions, removeBrokenJunctions]);

        layout.Controls.Add(new Label { Text = "Automatyczne sprawdzanie a&ktualizacji", AutoSize = true });
        updateFrequency.Items.AddRange(UpdateFrequency.Options);
        updateFrequency.SelectedItem = UpdateFrequency.Options.Single(option => option.Hours == selected.UpdateIntervalHours);
        Button checkUpdate = new() { Text = "Sprawdź akt&ualizacje…", AutoSize = true };
        checkUpdate.Click += async (_, _) => await checkForUpdates(this);
        layout.Controls.Add(ActionRow(updateFrequency, checkUpdate));
        Button viewNotes = new() { Text = "Ostatnie &uwagi…", AutoSize = true, Enabled = hasNotes };
        Button openLog = new() { Text = "Otwórz dziennik czy&szczenia", AutoSize = true };
        viewNotes.Click += (_, _) => showNotes(this);
        openLog.Click += (_, _) => openErrorLog(this);
        layout.Controls.Add(ActionRow(viewNotes, openLog));

        Button selectAll = new() { Text = "&Zaznacz wszystkie", AutoSize = true };
        Button clearAll = new() { Text = "Od&znacz wszystkie", AutoSize = true };
        Button save = new() { Text = "Za&pisz", AutoSize = true, DialogResult = DialogResult.OK };
        Button cancel = new() { Text = "&Anuluj", AutoSize = true, DialogResult = DialogResult.Cancel };
        selectAll.Click += (_, _) => SetAll(true);
        clearAll.Click += (_, _) => SetAll(false);
        layout.Controls.Add(ActionRow(selectAll, clearAll, save, cancel));
        Controls.Add(layout);

        AcceptButton = save;
        CancelButton = cancel;
        ActiveControl = targets;
    }

    private static FlowLayoutPanel ActionRow(params Control[] controls)
    {
        FlowLayoutPanel row = new() { AutoSize = true, WrapContents = false };
        row.Controls.AddRange(controls);
        return row;
    }

    private HashSet<string> CheckedTargets() =>
        targets.CheckedItems.Cast<CleanupTarget>().Select(option => option.Id).Concat(unavailable).ToHashSet(StringComparer.Ordinal);

    private void RefreshTargets(IReadOnlySet<string> checkedTargets, int focusIndex)
    {
        targets.BeginUpdate();
        try
        {
            targets.Items.Clear();
            foreach (CleanupTarget option in factory.Where(option => !hidden.Contains(option.Id) && !option.Categories.All(hidden.Contains))
                .Concat(custom.Select(folder => new CleanupTarget(folder.Id, folder.Label))))
                targets.Items.Add(option, checkedTargets.Contains(option.Id) || option.Categories.Any(checkedTargets.Contains));
            if (targets.Items.Count > 0)
                targets.SelectedIndex = Math.Clamp(focusIndex, 0, targets.Items.Count - 1);
        }
        finally
        {
            targets.EndUpdate();
        }
        UpdateActions();
    }

    private CustomFolder? SelectedFolder() => targets.SelectedItem is CleanupTarget item
        ? custom.Find(folder => folder.Id == item.Id) : null;

    private void UpdateActions()
    {
        edit.Enabled = SelectedFolder() is not null;
        remove.Enabled = targets.SelectedIndex >= 0;
        removeAll.Enabled = targets.Items.Count > 0;
    }

    private void EditFolder(CustomFolder? current)
    {
        using CustomFolderForm dialog = new(current, custom);
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        CustomFolder folder = dialog.Folder!;
        HashSet<string> enabled = CheckedTargets();
        int index = targets.SelectedIndex;
        if (current is null)
        {
            index = targets.Items.Count;
            custom.Add(folder);
            enabled.Add(folder.Id);
        }
        else
        {
            custom[custom.IndexOf(current)] = folder;
        }
        RefreshTargets(enabled, index);
        targets.Focus();
    }

    private void RemoveSelected()
    {
        if (targets.SelectedItem is not CleanupTarget item)
            return;
        int index = targets.SelectedIndex;
        HashSet<string> enabled = CheckedTargets();
        enabled.Remove(item.Id);
        if (SelectedFolder() is CustomFolder folder)
            custom.Remove(folder);
        else
            hidden.Add(item.Id);
        RefreshTargets(enabled, index);
        targets.Focus();
        Announce($"Usunięto z listy. {item.Label}");
    }

    private void ReplaceCatalog(bool restore)
    {
        string question = restore
            ? "Przywrócić fabryczną listę i zaznaczenia oraz usunąć z listy własne foldery?"
            : "Usunąć wszystkie pozycje z listy czyszczenia?";
        if (MessageBox.Show(this, question, Text, MessageBoxButtons.YesNo,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        custom.Clear();
        hidden.Clear();
        unavailable.Clear();
        if (!restore)
            hidden.UnionWith(CleanupTargets.All());
        RefreshTargets(restore ? CleanupTargets.Defaults() : new HashSet<string>(), 0);
        targets.Focus();
        Announce(restore ? "Przywrócono pozycje fabryczne." : "Usunięto wszystkie pozycje z listy.");
    }

    private void SetAll(bool selected)
    {
        for (int index = 0; index < targets.Items.Count; index++)
            targets.SetItemChecked(index, selected);
        if (!selected)
            unavailable.Clear();
        Announce(selected ? "Zaznaczono wszystkie miejsca czyszczenia." : "Odznaczono wszystkie miejsca czyszczenia.");
    }

    private void Announce(string message)
    {
        AccessibilityObject.RaiseAutomationNotification(AutomationNotificationKind.ActionCompleted,
            AutomationNotificationProcessing.MostRecent, message);
    }
}

internal sealed class ExclusionsForm : Form
{
    private readonly ListBox exclusions = new()
    {
        AccessibleName = "Wykluczone pliki i foldery", DisplayMember = nameof(ExcludedPath.Label),
        HorizontalScrollbar = true, Size = new Size(625, 170)
    };
    private readonly Button edit = new() { Text = "&Edytuj wyjątek…", AutoSize = true };
    private readonly Button remove = new() { Text = "Usuń &wyjątek", AutoSize = true };

    public ExcludedPath[] Entries => [.. exclusions.Items.Cast<ExcludedPath>()];

    public ExclusionsForm(IEnumerable<ExcludedPath> paths)
    {
        Text = "Wyjątki czyszczenia";
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FlowLayoutPanel layout = new()
        {
            AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(12)
        };
        layout.Controls.Add(new Label { Text = "Wykluczone pliki i &foldery", AutoSize = true });
        layout.Controls.Add(exclusions);
        exclusions.Items.AddRange(paths.Cast<object>().ToArray());
        if (exclusions.Items.Count > 0)
            exclusions.SelectedIndex = 0;
        UpdateActions();
        exclusions.SelectedIndexChanged += (_, _) => UpdateActions();
        exclusions.KeyDown += (_, e) =>
        {
            if (e.KeyData != Keys.Delete)
                return;
            e.SuppressKeyPress = true;
            RemoveSelected();
        };
        Button add = new() { Text = "&Dodaj wyjątek…", AutoSize = true };
        Button file = new() { Text = "Dodaj &pliki…", AutoSize = true };
        add.Click += (_, _) => EditEntry(null);
        edit.Click += (_, _) => EditEntry((ExcludedPath?)exclusions.SelectedItem);
        file.Click += (_, _) =>
        {
            using OpenFileDialog picker = new() { Multiselect = true };
            if (picker.ShowDialog(this) == DialogResult.OK)
                foreach (string selected in picker.FileNames)
                    AddFile(selected);
        };
        remove.Click += (_, _) => RemoveSelected();
        FlowLayoutPanel actions = new() { AutoSize = true, WrapContents = false };
        actions.Controls.AddRange([add, edit, remove, file]);
        layout.Controls.Add(actions);
        Button save = new() { Text = "&Zapisz wyjątki", AutoSize = true, DialogResult = DialogResult.OK };
        Button cancel = new() { Text = "&Anuluj", AutoSize = true, DialogResult = DialogResult.Cancel };
        FlowLayoutPanel close = new() { AutoSize = true };
        close.Controls.AddRange([save, cancel]);
        layout.Controls.Add(close);
        Controls.Add(layout);
        AcceptButton = save;
        CancelButton = cancel;
        ActiveControl = exclusions.Items.Count == 0 ? add : exclusions;
    }

    private void UpdateActions()
    {
        edit.Enabled = exclusions.SelectedIndex >= 0;
        remove.Enabled = edit.Enabled;
    }

    private void EditEntry(ExcludedPath? current)
    {
        int index = exclusions.SelectedIndex;
        using ExcludedPathForm dialog = new(current, Entries);
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        if (current is null)
            index = exclusions.Items.Add(dialog.Entry!);
        else
            exclusions.Items[index] = dialog.Entry!;
        exclusions.SelectedIndex = index;
        exclusions.Focus();
    }

    private void AddFile(string value)
    {
        try
        {
            string canonical = CleanupExclusions.Normalize(value);
            int index = Array.FindIndex(Entries, entry => entry.Path.Equals(canonical, StringComparison.OrdinalIgnoreCase));
            exclusions.SelectedIndex = index >= 0 ? index : exclusions.Items.Add(new ExcludedPath(canonical));
            exclusions.Focus();
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        {
            MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void RemoveSelected()
    {
        int index = exclusions.SelectedIndex;
        if (index < 0)
            return;
        exclusions.Items.RemoveAt(index);
        exclusions.SelectedIndex = Math.Min(index, exclusions.Items.Count - 1);
        exclusions.Focus();
    }
}

internal sealed class ExcludedPathForm : PathEditorForm
{
    public ExcludedPath? Entry { get; private set; }

    public ExcludedPathForm(ExcludedPath? current, IReadOnlyList<ExcludedPath> existing)
        : base(current is null ? "Dodaj wyjątek" : "Edytuj wyjątek", "wyjątku",
            current?.Path, current?.Description, includeFiles: true)
    {
        AddActions("&Zapisz wyjątek", (_, _) =>
        {
            try
            {
                string canonical = CleanupExclusions.Normalize(PathInput.Text.Trim());
                if (existing.Any(other => !ReferenceEquals(other, current)
                    && other.Path.Equals(canonical, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Ten wyjątek już jest na liście.");
                Entry = new(canonical, DescriptionInput.Text.Trim());
                DialogResult = DialogResult.OK;
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or IOException)
            {
                ShowPathError(error);
            }
        });
    }
}

internal sealed class CustomFolderForm : PathEditorForm
{
    public CustomFolder? Folder { get; private set; }

    public CustomFolderForm(CustomFolder? current, IReadOnlyList<CustomFolder> existing)
        : base(current is null ? "Dodaj własny folder" : "Edytuj własny folder", "folderu",
            current?.Path, current?.Description, includeFiles: false)
    {
        Fields.Controls.Add(new Label { Text = "&Tryb czyszczenia", AutoSize = true });
        ComboBox mode = new() { AccessibleName = "Tryb czyszczenia", DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        mode.Items.AddRange([CustomFolder.ModeLabel(CustomFolder.All), CustomFolder.ModeLabel(CustomFolder.Folders)]);
        mode.SelectedIndex = current?.Mode == CustomFolder.All ? 0 : 1;
        Fields.Controls.Add(mode);
        AddActions("&Zapisz folder", (_, _) =>
        {
            try
            {
                CustomFolder folder = new(current?.Id ?? $"custom:{Guid.NewGuid():N}", PathInput.Text.Trim(),
                    mode.SelectedIndex == 0 ? CustomFolder.All : CustomFolder.Folders, DescriptionInput.Text.Trim());
                string canonical = current is not null && current.Path.Equals(folder.Path, StringComparison.OrdinalIgnoreCase)
                    ? current.Path : Cleaner.ValidateCustomFolder(folder);
                if (existing.Any(other => other.Id != folder.Id && other.Path.Equals(canonical, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Ten folder już jest na liście.");
                Folder = folder with { Path = canonical };
                DialogResult = DialogResult.OK;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or ArgumentException)
            {
                ShowPathError(error);
            }
        });
    }
}

internal abstract class PathEditorForm : Form
{
    protected FlowLayoutPanel Fields { get; }
    protected TextBox DescriptionInput { get; }
    protected TextBox PathInput { get; }

    protected PathEditorForm(string title, string entryType, string? path, string? description, bool includeFiles)
    {
        Text = title;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Fields = new()
        {
            AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(12)
        };
        DescriptionInput = new() { AccessibleName = "Opis", Width = 480, Text = description ?? "" };
        Fields.Controls.Add(new Label { Text = "&Opis", AutoSize = true });
        Fields.Controls.Add(DescriptionInput);
        PathInput = new() { AccessibleName = $"Ścieżka {entryType}", Width = 480, Text = path ?? "" };
        Fields.Controls.Add(new Label { Text = $"Ś&cieżka {entryType}", AutoSize = true });
        Button browse = new() { Text = "&Przeglądaj…", AutoSize = true };
        if (includeFiles)
        {
            ContextMenuStrip menu = new();
            menu.Items.Add("Wybierz &plik…", null, (_, _) => BrowseFile());
            menu.Items.Add("Wybierz &folder…", null, (_, _) => BrowseFolder());
            browse.Click += (_, _) => menu.Show(browse, new Point(0, browse.Height));
            Disposed += (_, _) => menu.Dispose();
        }
        else
        {
            browse.Click += (_, _) => BrowseFolder();
        }
        FlowLayoutPanel pathRow = new() { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        pathRow.Controls.AddRange([PathInput, browse]);
        Fields.Controls.Add(pathRow);
        Controls.Add(Fields);
        ActiveControl = DescriptionInput;
    }

    protected void AddActions(string saveLabel, EventHandler handler)
    {
        Button save = new() { Text = saveLabel, AutoSize = true };
        Button cancel = new() { Text = "&Anuluj", AutoSize = true, DialogResult = DialogResult.Cancel };
        save.Click += handler;
        FlowLayoutPanel actions = new() { AutoSize = true };
        actions.Controls.AddRange([save, cancel]);
        Fields.Controls.Add(actions);
        AcceptButton = save;
        CancelButton = cancel;
    }

    protected void ShowPathError(Exception error)
    {
        MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        PathInput.Focus();
    }

    private void BrowseFolder()
    {
        using FolderBrowserDialog picker = new() { SelectedPath = PathInput.Text, ShowNewFolderButton = false };
        if (picker.ShowDialog(this) == DialogResult.OK)
            PathInput.Text = picker.SelectedPath;
        PathInput.Focus();
    }

    private void BrowseFile()
    {
        using OpenFileDialog picker = new() { FileName = PathInput.Text };
        if (picker.ShowDialog(this) == DialogResult.OK)
            PathInput.Text = picker.FileName;
        PathInput.Focus();
    }
}
