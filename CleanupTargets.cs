using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace TrashCleaner;

internal sealed record CleanupTarget(string Id, string Label)
{
    public string[] Categories { get; init; } = [];
    public bool Default { get; init; }
}
internal sealed record CleanupAgeOption(int Days, string Label);
internal sealed record CleanupReporting(bool ShowSummary = false, bool AutoSave = false, bool AskToSave = false, bool LogErrors = true,
    bool AskToSaveLog = false, bool IncludePreservedFolders = false)
{
    [JsonIgnore]
    public bool IsEnabled => ShowSummary || AutoSave || AskToSave;
}

internal sealed record CleanupSelection(IReadOnlySet<string> Targets, int MinimumAgeDays)
{
    public IReadOnlyList<CustomFolder> CustomFolders { get; init; } = [];
    public IReadOnlySet<string> HiddenTargets { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlyList<ExcludedPath> Exclusions { get; init; } = [];
    public CleanupReporting Reporting { get; init; } = new();
    public bool RepairPermissions { get; init; }
    public bool RemoveBrokenJunctions { get; init; } = true;
    public int UpdateIntervalHours { get; init; } = 1;
}

internal sealed record CleanupLocation(
    string BasePath, string[] Components, bool PreserveTopFolders, Action? EnsureAvailable = null,
    Func<string, bool>? DirectFileFilter = null, string? DisplayPath = null)
{
    public string PhysicalPath => System.IO.Path.Combine([BasePath, .. Components]);
    public string Path => DisplayPath ?? PhysicalPath;
    public int MinimumAgeDays { get; init; }
    public bool IsCustom { get; init; }
    public bool AllowsPermissionRepair { get; init; }
    public bool RemoveBrokenJunctions { get; init; }
    public string? Description { get; init; }
    public CleanupExclusions Exclusions { get; init; } = CleanupExclusions.None;
}

internal static class CleanupTargets
{
    private sealed record Catalog(int DefaultManualAgeDays, CleanupAgeOption[] AgeOptions, CleanupTarget[] Targets);
    private static readonly Catalog Configuration = LoadCatalog();
    public static CleanupTarget[] Options => Configuration.Targets;
    public static CleanupAgeOption[] AgeOptions => Configuration.AgeOptions;
    public static int DefaultAgeDays => Configuration.DefaultManualAgeDays;

    public static int ValidateAge(int days) => AgeOptions.Any(option => option.Days == days)
        ? days : throw new InvalidDataException(LocalText.Get("Nieprawidłowy minimalny wiek plików."));

    public static HashSet<string> All() => Options.Select(option => option.Id).ToHashSet(StringComparer.Ordinal);
    public static HashSet<string> Defaults() => Options.Where(option => option.Default)
        .Select(option => option.Id).ToHashSet(StringComparer.Ordinal);

    public static HashSet<string> Parse(IEnumerable<string> ids, IEnumerable<CustomFolder>? customFolders = null)
    {
        HashSet<string> selected = ids.ToHashSet(StringComparer.Ordinal);
        HashSet<string> available = All();
        if (customFolders is not null)
            available.UnionWith(customFolders.Select(folder => folder.Id));
        if (selected.Any(id => !available.Contains(id) && !IsLocationId(id)))
            throw new InvalidDataException(LocalText.Get("W ustawieniach są nieznane pozycje czyszczenia."));
        return selected;
    }

    public static bool IsLocationId(string id) =>
        id is { Length: 68 } && id.StartsWith("loc:", StringComparison.Ordinal)
        && id.AsSpan(4).IndexOfAnyExcept("0123456789abcdef") < 0;

    public static CustomFolder[] ReadCustomFolders(IEnumerable<CustomFolder>? values)
    {
        CustomFolder[] folders = values?.Select(CustomFolder.Read).ToArray() ?? [];
        if (folders.Select(folder => folder.Id).Distinct(StringComparer.Ordinal).Count() != folders.Length
            || folders.Select(folder => folder.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != folders.Length)
            throw new InvalidDataException(LocalText.Get("W ustawieniach są powtórzone własne katalogi."));
        return folders;
    }

    private sealed record FactoryLocation(CleanupTarget Option, CleanupLocation Location);

    public static CleanupTarget[] FactoryOptions()
    {
        CleanupTarget[] locations = FactoryLocations().Select(entry => entry.Option).ToArray();
        HashSet<string> discovered = locations.SelectMany(option => option.Categories).ToHashSet(StringComparer.Ordinal);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local))
            return locations;

        Dictionary<string, string> browserPaths = new(StringComparer.Ordinal)
        {
            ["firefox"] = Path.Combine(local, "Mozilla", "Firefox", "Profiles"),
            ["chrome"] = Path.Combine(local, "Google", "Chrome", "User Data"),
            ["edge"] = Path.Combine(local, "Microsoft", "Edge", "User Data"),
            ["thunderbird"] = Path.Combine(local, "Thunderbird", "Profiles"),
            ["brave"] = Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"),
            ["vivaldi"] = Path.Combine(local, "Vivaldi", "User Data")
        };
        return [.. locations, .. Options
            .Where(option => browserPaths.ContainsKey(option.Id) && !discovered.Contains(option.Id))
            .Select(option => new CleanupTarget(option.Id, $"{option.Label} — {browserPaths[option.Id]}")
            {
                Categories = [option.Id]
            })];
    }

    public static CleanupSelection ForInteractive(CleanupSelection selection) => selection with
    {
        Targets = All().Concat(selection.CustomFolders.Select(folder => folder.Id)).ToHashSet(StringComparer.Ordinal)
    };

    public static IEnumerable<CleanupLocation> Resolve(CleanupSelection selection)
    {
        CleanupExclusions exclusions = new(selection.Exclusions.Select(item => item.Path));
        foreach (CustomFolder folder in selection.CustomFolders.Where(folder => selection.Targets.Contains(folder.Id)))
            yield return folder.Location() with
            {
                Exclusions = exclusions, AllowsPermissionRepair = true, Description = folder.Description,
                RemoveBrokenJunctions = selection.RemoveBrokenJunctions
            };

        foreach (FactoryLocation entry in FactoryLocations())
        {
            if (!selection.HiddenTargets.Contains(entry.Option.Id)
                && entry.Option.Categories.Any(category => !selection.HiddenTargets.Contains(category)
                    && (selection.Targets.Contains(entry.Option.Id) || selection.Targets.Contains(category))))
                yield return entry.Location with
                {
                    MinimumAgeDays = entry.Location.PreserveTopFolders ? 0 : selection.MinimumAgeDays,
                    Exclusions = exclusions,
                    RemoveBrokenJunctions = entry.Location.PreserveTopFolders && selection.RemoveBrokenJunctions
                };
        }
    }

    private static IEnumerable<FactoryLocation> FactoryLocations()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        Func<IEnumerable<string>> drives = () => [@"C:\", @"D:\"];
        var candidates = Options.SelectMany(option =>
        {
            var one = new HashSet<string>(StringComparer.Ordinal) { option.Id };
            IEnumerable<CleanupLocation> locations = EnumerateLocations(one, drives, windows, local, common,
                WindowsUpdateStatus.EnsureStopped, processRunning: null, roaming);
            if (option.Id == "userTemp")
                locations = locations.Concat(ConfiguredUserTemp());
            return locations.Select(location => (option, location));
        });

        foreach (var group in candidates.GroupBy(item => item.location.PhysicalPath, StringComparer.OrdinalIgnoreCase))
        {
            var (category, location) = group.First();
            string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(group.Key.ToUpperInvariant())));
            string label = location.Description is null ? category.Label : $"{category.Label} ({location.Description})";
            CleanupTarget option = new($"loc:{hash}", $"{label} — {location.Path}")
            {
                Categories = [.. group.Select(item => item.option.Id).Distinct(StringComparer.Ordinal)],
                Default = group.Any(item => item.option.Default)
            };
            yield return new(option, location with { Description = label });
        }
    }

    private static IEnumerable<CleanupLocation> ConfiguredUserTemp()
    {
        foreach (string name in new[] { "TEMP", "TMP" })
        {
            string? path = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
                continue;
            string folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            if (!folder.Equals("Temp", StringComparison.OrdinalIgnoreCase)
                && !folder.Equals("Tmp", StringComparison.OrdinalIgnoreCase))
                continue;

            CustomFolder temp;
            try
            {
                temp = new("", CustomFolder.Normalize(path), CustomFolder.All);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            if (temp.Path.Equals(@"C:\Temp", StringComparison.OrdinalIgnoreCase))
                continue;
            yield return temp.Location();
        }
    }

    internal static IEnumerable<CleanupLocation> Resolve(IReadOnlySet<string> selected,
        Func<IEnumerable<string>> drives, string windows, string userData, string programData, Action updateGate,
        Func<string, bool>? processRunning, int minimumAgeDays, string? roamingData)
    {
        return EnumerateLocations(selected, drives, windows, userData, programData, updateGate, processRunning, roamingData)
            .Select(location => location.PreserveTopFolders ? location : location with { MinimumAgeDays = minimumAgeDays });
    }

    private static IEnumerable<CleanupLocation> EnumerateLocations(IReadOnlySet<string> selected,
        Func<IEnumerable<string>> drives, string windows, string userData, string programData, Action updateGate,
        Func<string, bool>? processRunning, string? roamingData)
    {
        if (selected.Contains("trash"))
        {
            foreach (CleanupLocation location in TrashOnDrives(drives()))
                yield return location;
        }

        if (selected.Contains("userTemp") && Absolute(userData) is string user)
            yield return Cache(user, ["Temp"]);

        if (selected.Contains("cTemp"))
            yield return Cache(@"C:\", ["Temp"]);

        if (Absolute(windows) is string system)
        {
            if (selected.Contains("windowsTemp"))
            {
                yield return Cache(system, ["Temp"]);
                yield return Cache(system, ["SystemTemp"]);
            }

            if (selected.Contains("updateDownloads"))
                yield return Cache(system, ["SoftwareDistribution", "Download"], updateGate);
        }

        if (selected.Contains("shaderCache") && Absolute(userData) is string local)
            yield return Cache(local, ["D3DSCache"]);

        if (selected.Contains("errorReports"))
        {
            string[] archive = ["Microsoft", "Windows", "WER", "ReportArchive"];
            if (Absolute(userData) is string profile)
                yield return Cache(profile, archive);
            if (Absolute(programData) is string common)
                yield return Cache(common, archive);
        }

        if (Absolute(userData) is string appData)
        {
            foreach (CleanupLocation location in ApplicationCaches.Resolve(selected, appData, processRunning, roamingData))
                yield return location;
        }
    }

    public static IEnumerable<CleanupLocation> TrashOnDrives(IEnumerable<string> drives) =>
        drives.Select(drive => new CleanupLocation(drive, ["work", "Trash"], PreserveTopFolders: true)
        {
            AllowsPermissionRepair = true,
            RemoveBrokenJunctions = true
        });

    internal static CleanupLocation Cache(string folder, string[] children, Action? guard = null,
        Func<string, bool>? directFileFilter = null, string? displayPath = null)
    {
        string root = Path.GetPathRoot(folder)!;
        string[] components = folder[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        return new(root, [.. components, .. children], PreserveTopFolders: false, guard, directFileFilter, displayPath);
    }

    private static string? Absolute(string folder) =>
        Path.IsPathFullyQualified(folder) ? Path.GetFullPath(folder) : null;

    private static Catalog LoadCatalog()
    {
        using Stream schema = typeof(CleanupTargets).Assembly.GetManifestResourceStream("TrashCleaner.CleanupTargets.json")!;
        Catalog catalog = JsonSerializer.Deserialize<Catalog>(schema)!;
        return catalog with
        {
            Targets = catalog.Targets.Select(option => option with { Label = LocalText.Get(option.Label) }).ToArray(),
            AgeOptions = catalog.AgeOptions.Select(option => option with { Label = LocalText.Get(option.Label) }).ToArray()
        };
    }
}
