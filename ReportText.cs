using System.Globalization;
using System.Text;

namespace TrashCleaner;

internal sealed record InteractiveLocation(int Index, string Label);

internal static class ReportText
{
    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
    private const string NothingToRemove = "Brak rzeczy do usunięcia.";

    public static Counts Removable(ScanResult scan) =>
        scan.Drives.Aggregate(new Counts(), (sum, drive) => sum + drive.Removable);

    private static Counts Total(ScanResult scan) =>
        scan.Drives.Aggregate(new Counts(), (sum, drive) => sum + drive.Total);

    public static string Create(ScanResult scan, CleanupResult? cleanup, Issues? cleanupScanIssues = null)
    {
        StringBuilder text = new();
        if (cleanup is not null)
            text.Append(Cleanup(cleanup, cleanupScanIssues)).AppendLine();

        if (scan.Drives.Count == 0)
        {
            text.AppendLine(EmptyStatus(scan));
            AppendIssues(text, scan.Issues, "Uwagi ze skanowania");
            return text.ToString().TrimEnd();
        }

        foreach (DrivePlan drive in scan.Drives)
        {
            text.AppendLine(drive.Path);
            text.AppendLine($"Znaleziono — {Describe(drive.Total)}");
            text.AppendLine($"Do usunięcia — {Describe(drive.Removable)}");
            text.AppendLine();
        }

        Counts removable = Removable(scan);
        text.AppendLine($"Łącznie znaleziono — {Describe(Total(scan))}");
        text.AppendLine($"Łącznie do usunięcia — {Describe(removable)}");
        AppendIssues(text, scan.Issues, "Uwagi ze skanowania");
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
            text.AppendLine($"{path} — usunięto {Describe(removed)}");

        text.AppendLine($"Łącznie usunięto — {Describe(Removed(cleanup))}");
        AppendIssues(text, cleanup.Issues, "Uwagi z czyszczenia", includeIssueDetails);
        if (scanIssues is not null)
            AppendIssues(text, scanIssues, "Uwagi ze skanowania", includeIssueDetails);
        return text.ToString();
    }

    public static string Summary(ScanResult scan, CleanupResult? cleanup = null, Issues? cleanupScanIssues = null)
    {
        StringBuilder text = new();
        if (cleanup is not null)
        {
            text.AppendLine(CleanupStatus(cleanup, cleanupScanIssues));
            text.AppendLine($"Łącznie usunięto — {Describe(Removed(cleanup))}.");
        }
        if (scan.Drives.Count == 0)
        {
            text.AppendLine(EmptyStatus(scan));
        }
        else
        {
            text.AppendLine($"Łącznie znaleziono — {Describe(Total(scan))}.");
            Counts removable = Removable(scan);
            text.AppendLine(removable.HasEntries ? $"Do usunięcia — {Describe(removable)}." : NothingToRemove);
        }

        if (scan.Issues.Count > 0)
            text.AppendLine($"Uwagi ze skanowania — {scan.Issues.Count.ToString("N0", Polish)}.");
        return text.ToString().TrimEnd();
    }

    public static string Confirmation(ScanResult scan) =>
        Summary(scan) + Environment.NewLine + "Czy trwale usunąć wskazane elementy?";

    public static string CleanupAnnouncement(CleanupResult cleanup, Issues scanIssues)
    {
        Counts removed = Removed(cleanup);
        if (!removed.HasEntries && cleanup.Issues.Count + scanIssues.Count == 0)
            return NothingToRemove;
        string files = Quantity(removed.Files, "plik", "pliki", "plików");
        string folders = Quantity(removed.Folders, "folder", "foldery", "folderów");
        string space = cleanup.Details?.EstimatedFreedBytes is long allocated
            ? $"Szacunkowo odzyskano {SpokenSize(allocated)} miejsca na dysku."
            : $"Rozmiar usuniętych plików to {SpokenSize(removed.Bytes)}.";
        string result = $"Wyczyszczono {files} i {folders}. {space}";
        return cleanup.Issues.Count + scanIssues.Count == 0
            ? result
            : result + " Czyszczenie zakończone z uwagami.";
    }

    private static string SpokenSize(long bytes) => bytes < 1024
        ? Quantity(bytes, "bajt", "bajty", "bajtów") : Size(bytes, includeExactBytes: false);

    private static Counts Removed(CleanupResult cleanup) =>
        cleanup.Drives.Aggregate(new Counts(), (sum, drive) => sum + drive.Removed);

    private static string CleanupStatus(CleanupResult cleanup, Issues? scanIssues) =>
        cleanup.Issues.Count + (scanIssues?.Count ?? 0) == 0 ? "Czyszczenie zakończone." : "Czyszczenie zakończone z uwagami.";

    private static string EmptyStatus(ScanResult scan) => scan.Issues.Count == 0
        ? NothingToRemove
        : "Nie udało się sprawdzić wybranych miejsc.";

    public static InteractiveLocation[] InteractiveLocations(ScanResult scan) =>
        scan.Drives.Select((drive, index) => (drive, index)).Where(row => row.drive.Removable.HasEntries)
            .Select(row =>
            {
                string description = row.drive.Location.Description ?? "";
                string name = string.IsNullOrWhiteSpace(description) ? row.drive.Path : $"{description} — {row.drive.Path}";
                return new InteractiveLocation(row.index, $"{name} — {Size(row.drive.Removable.Bytes, includeExactBytes: false)}");
            }).ToArray();

    public static string Describe(Counts counts) =>
        $"pliki {counts.Files.ToString("N0", Polish)}, katalogi {counts.Folders.ToString("N0", Polish)}, rozmiar {Size(counts.Bytes)}";

    private static string Quantity(long value, string singular, string few, string many)
    {
        long lastDigit = value % 10;
        long lastTwoDigits = value % 100;
        string noun = value == 1 ? singular
            : lastDigit is >= 2 and <= 4 && lastTwoDigits is not (>= 12 and <= 14) ? few : many;
        return $"{value.ToString("N0", Polish)} {noun}";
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
            return $"{bytes.ToString(Polish)} B";

        string size = $"{value.ToString("0.##", Polish)} {Units[unit]}";
        return includeExactBytes ? $"{size} ({bytes.ToString("N0", Polish)} bajtów)" : size;
    }

    public static string Notes(Issues scanIssues, Issues cleanupIssues)
    {
        StringBuilder text = new();
        AppendIssues(text, scanIssues, "Uwagi ze skanowania");
        AppendIssues(text, cleanupIssues, "Uwagi z czyszczenia");
        return text.ToString().Trim();
    }

    private static void AppendIssues(StringBuilder text, Issues issues, string title, bool includeDetails = true)
    {
        if (issues.Count == 0)
            return;

        text.AppendLine().AppendLine($"{title} ({issues.Count.ToString("N0", Polish)})");
        if (includeDetails)
        {
            foreach (string issue in issues.Details)
                text.AppendLine(issue);
        }
    }
}
