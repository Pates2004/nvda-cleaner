namespace TrashCleaner;

internal sealed class InteractiveCleanupForm : Form
{
    private readonly ScanResult scan;
    private readonly CheckedListBox locations = new()
    {
        AccessibleName = "Miejsca do usunięcia", DisplayMember = nameof(InteractiveLocation.Label),
        CheckOnClick = true, Dock = DockStyle.Fill, HorizontalScrollbar = true, TabIndex = 0
    };
    private readonly Button remove = new() { Text = "&Usuń wybrane", AutoSize = true };

    public ScanResult Selection => scan.SelectLocations(locations.CheckedItems.Cast<InteractiveLocation>().Select(row => row.Index));

    public InteractiveCleanupForm(ScanResult scan, bool repairPermissions)
    {
        this.scan = scan;
        Text = "Czyszczenie interaktywne";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(800, 390);
        MinimumSize = new Size(530, 290);
        AutoScaleMode = AutoScaleMode.Dpi;

        InteractiveLocation[] rows = ReportText.InteractiveLocations(scan);
        string intro = rows.Length > 0 ? "Zaznacz miejsca, z których chcesz trwale usunąć pliki." : "Brak rzeczy do usunięcia.";
        if (scan.Issues.Count > 0)
            intro += $" Uwagi ze skanowania — {scan.Issues.Count}.";
        if (repairPermissions && scan.Drives.Any(plan => plan.Removable.HasEntries && plan.Location.AllowsPermissionRepair))
            intro += " Przy odmowie dostępu program może tymczasowo zdjąć zakaz usuwania z Twoich plików.";

        TableLayoutPanel layout = new() { ColumnCount = 1, RowCount = 3, Dock = DockStyle.Fill, Padding = new Padding(12) };
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        Label introduction = new() { Text = intro, AutoSize = true, AccessibleRole = AccessibleRole.StaticText };
        layout.Controls.Add(introduction, 0, 0);
        layout.SizeChanged += (_, _) =>
            introduction.MaximumSize = new Size(Math.Max(1, layout.ClientSize.Width - layout.Padding.Horizontal - introduction.Margin.Horizontal), 0);
        layout.Controls.Add(locations, 0, 1);

        Button selectAll = new() { Text = "&Zaznacz wszystkie", AutoSize = true, Enabled = rows.Length != 0 };
        Button deselectAll = new() { Text = "&Odznacz wszystkie", AutoSize = true, Enabled = rows.Length != 0 };
        Button cancel = new() { Text = "&Nie usuwaj", AutoSize = true, DialogResult = DialogResult.Cancel };
        remove.DialogResult = DialogResult.OK;
        remove.Enabled = rows.Length != 0;
        selectAll.Click += (_, _) => SetAll(true);
        deselectAll.Click += (_, _) => SetAll(false);
        foreach (InteractiveLocation row in rows)
            locations.Items.Add(row, isChecked: true);
        locations.ItemCheck += (_, e) =>
        {
            int remaining = locations.CheckedItems.Count;
            if (e.CurrentValue == CheckState.Checked)
                remaining--;
            if (e.NewValue == CheckState.Checked)
                remaining++;
            remove.Enabled = remaining > 0;
        };
        FlowLayoutPanel buttons = new() { Dock = DockStyle.Fill, AutoSize = true, TabIndex = 1 };
        buttons.Controls.AddRange([selectAll, deselectAll, remove, cancel]);
        layout.Controls.Add(buttons, 0, 2);
        Controls.Add(layout);

        CancelButton = cancel;
        if (rows.Length > 0)
            locations.SelectedIndex = 0;
        ActiveControl = rows.Length == 0 ? cancel : locations;
    }

    private void SetAll(bool selected)
    {
        for (int index = 0; index < locations.Items.Count; index++)
            locations.SetItemChecked(index, selected);
    }
}
