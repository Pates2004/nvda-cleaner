using System.Globalization;
using System.Text;

namespace TrashCleaner;

internal sealed record InteractiveLocation(int Index, string Label);

internal static class ReportText
{
    private static readonly CultureInfo DisplayCulture = LocalText.Culture;
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
    private static readonly string NothingToRemove = LocalText.Get("Brak rzeczy do usunięcia.");

    public static Counts Removable(ScanResult scan) =>
        scan.Drives.Aggregate(new Counts(), (sum, drive) => sum + drive.Removable);

    private static Counts Found(DrivePlan drive, bool includePreservedFolders) =>
        includePreservedFolders ? drive.Total : drive.Total with { Folders = drive.Total.Folders - drive.PreservedFolders };

    private static Counts Found(ScanResult scan, bool includePreservedFolders) =>
        scan.Drives.Aggregate(new Counts(), (sum, drive) => sum + Found(drive, includePreservedFolders));

    public static string Create(ScanResult scan, CleanupResult? cleanup, Issues? cleanupScanIssues = null,
        bool includePreservedFolders = false)
    {
        StringBuilder text = new();
        if (cleanup is not null)
            text.Append(Cleanup(cleanup, cleanupScanIssues)).AppendLine();

        if (scan.Drives.Count == 0)
        {
            text.AppendLine(EmptyStatus(scan));
            AppendIssues(text, scan.Issues, LocalText.Get("Uwagi ze skanowania"));
            return text.ToString().TrimEnd();
        }

        foreach (DrivePlan drive in scan.Drives)
        {
            text.AppendLine(drive.Path);
            text.AppendLine(LocalText.Format($"Znaleziono — {Describe(Found(drive, includePreservedFolders))}"));
            text.AppendLine(LocalText.Format($"Do usunięcia — {Describe(drive.Removable)}"));
            text.AppendLine();
        }

        Counts removable = Removable(scan);
        text.AppendLine(LocalText.Format($"Łącznie znaleziono — {Describe(Found(scan, includePreservedFolders))}"));
        text.AppendLine(LocalText.Format($"Łącznie do usunięcia — {Describe(removable)}"));
        AppendIssues(text, scan.Issues, LocalText.Get("Uwagi ze skanowania"));
        text.AppendLine();
        if (!removable.HasEntries)
            text.AppendLine(NothingToRemove);
        return text.ToString().TrimEnd();
    }

    public static string Cleanup(CleanupResult cleanup, Issues? scanIssues = null, bool includeIssueDetails = true)
    {
        StringBuilder text = new();
        text.AppendLine(CleanupStatus(cleanup, scanIssues));
        foreach (var (path, removed) in cleanup.Drives)
            text.AppendLine(LocalText.Format($"{path} — usunięto {Describe(removed)}"));

        text.AppendLine(LocalText.Format($"Łącznie usunięto — {Describe(Removed(cleanup))}"));
        AppendIssues(text, cleanup.Issues, LocalText.Get("Uwagi z czyszczenia"), includeIssueDetails);
        if (scanIssues is not null)
            AppendIssues(text, scanIssues, LocalText.Get("Uwagi ze skanowania"), includeIssueDetails);
        return text.ToString();
    }

    public static string Summary(ScanResult scan, CleanupResult? cleanup = null, Issues? cleanupScanIssues = null,
        bool includePreservedFolders = false)
    {
        StringBuilder text = new();
        if (cleanup is not null)
        {
            text.AppendLine(CleanupStatus(cleanup, cleanupScanIssues));
            text.AppendLine(LocalText.Format($"Łącznie usunięto — {Describe(Removed(cleanup))}."));
        }
        if (scan.Drives.Count == 0)
        {
            text.AppendLine(EmptyStatus(scan));
        }
        else
        {
            text.AppendLine(LocalText.Format($"Łącznie znaleziono — {Describe(Found(scan, includePreservedFolders))}."));
            Counts removable = Removable(scan);
            text.AppendLine(removable.HasEntries ? LocalText.Format($"Do usunięcia — {Describe(removable)}.") : NothingToRemove);
        }

        if (scan.Issues.Count > 0)
            text.AppendLine(LocalText.Format($"Uwagi ze skanowania — {scan.Issues.Count.ToString("N0", DisplayCulture)}."));
        return text.ToString().TrimEnd();
    }

    public static string Confirmation(ScanResult scan, bool includePreservedFolders) =>
        Summary(scan, includePreservedFolders: includePreservedFolders) + Environment.NewLine +
        LocalText.Get("Czy trwale usunąć wskazane elementy?");

    public static string CleanupAnnouncement(CleanupResult cleanup, Issues scanIssues)
    {
        Counts removed = Removed(cleanup);
        if (!removed.HasEntries && cleanup.Issues.Count + scanIssues.Count == 0)
            return NothingToRemove;
        string files = Quantity(removed.Files, LocalText.Get("plik"), LocalText.Get("pliki"), LocalText.Get("plików"));
        string folders = Quantity(removed.Folders, LocalText.Get("folder"), LocalText.Get("foldery"), LocalText.Get("folderów"));
        string space = cleanup.Details?.EstimatedFreedBytes is long allocated
            ? LocalText.Format($"Szacunkowo odzyskano {SpokenSize(allocated)} miejsca na dysku.")
            : LocalText.Format($"Rozmiar usuniętych plików to {SpokenSize(removed.Bytes)}.");
        string result = LocalText.Format($"Wyczyszczono {files} i {folders}. {space}");
        return cleanup.Issues.Count + scanIssues.Count == 0
            ? result
            : result + LocalText.Get(" Czyszczenie zakończone z uwagami.");
    }

    private static string SpokenSize(long bytes) => bytes < 1024
        ? Quantity(bytes, LocalText.Get("bajt"), LocalText.Get("bajty"), LocalText.Get("bajtów")) : Size(bytes, includeExactBytes: false);

    private static Counts Removed(CleanupResult cleanup) =>
        cleanup.Drives.Aggregate(new Counts(), (sum, drive) => sum + drive.Removed);

    private static string CleanupStatus(CleanupResult cleanup, Issues? scanIssues) =>
        cleanup.Issues.Count + (scanIssues?.Count ?? 0) == 0 ? LocalText.Get("Czyszczenie zakończone.") : LocalText.Get("Czyszczenie zakończone z uwagami.");

    private static string EmptyStatus(ScanResult scan) => scan.Issues.Count == 0
        ? NothingToRemove
        : LocalText.Get("Nie udało się sprawdzić wybranych miejsc.");

    public static InteractiveLocation[] InteractiveLocations(ScanResult scan) =>
        scan.Drives.Select((drive, index) => (drive, index)).Where(row => row.drive.Removable.HasEntries)
            .Select(row =>
            {
                string description = row.drive.Location.Description ?? "";
                string name = string.IsNullOrWhiteSpace(description) ? row.drive.Path : $"{description} — {row.drive.Path}";
                return new InteractiveLocation(row.index, $"{name} — {Size(row.drive.Removable.Bytes, includeExactBytes: false)}");
            }).ToArray();

    public static string Describe(Counts counts) =>
        LocalText.Format($"pliki {counts.Files.ToString("N0", DisplayCulture)}, katalogi {counts.Folders.ToString("N0", DisplayCulture)}, rozmiar {Size(counts.Bytes)}");

    private static string Quantity(long value, string singular, string few, string many)
    {
        long lastDigit = value % 10;
        long lastTwoDigits = value % 100;
        string noun = value == 1 ? singular
            : !LocalText.IsEnglish && lastDigit is >= 2 and <= 4 && lastTwoDigits is not (>= 12 and <= 14) ? few : many;
        return $"{value.ToString("N0", DisplayCulture)} {noun}";
    }

    private static string Size(long bytes, bool includeExactBytes = true)
    {
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        if (unit == 0)
            return $"{bytes.ToString(DisplayCulture)} B";

        string size = $"{value.ToString("0.##", DisplayCulture)} {Units[unit]}";
        return includeExactBytes ? LocalText.Format($"{size} ({bytes.ToString("N0", DisplayCulture)} bajtów)") : size;
    }

    public static string Notes(Issues scanIssues, Issues cleanupIssues)
    {
        StringBuilder text = new();
        AppendIssues(text, scanIssues, LocalText.Get("Uwagi ze skanowania"));
        AppendIssues(text, cleanupIssues, LocalText.Get("Uwagi z czyszczenia"));
        return text.ToString().Trim();
    }

    private static void AppendIssues(StringBuilder text, Issues issues, string title, bool includeDetails = true)
    {
        if (issues.Count == 0)
            return;

        text.AppendLine().AppendLine($"{title} ({issues.Count.ToString("N0", DisplayCulture)})");
        if (includeDetails)
        {
            foreach (string issue in issues.Details)
                text.AppendLine(issue);
        }
    }
}
