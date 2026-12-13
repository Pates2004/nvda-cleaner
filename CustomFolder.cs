using System.Text.Json.Serialization;

namespace TrashCleaner;

internal sealed record CustomFolder(string Id, string Path, string Mode, string? Description = null)
{
    public const string All = "all";
    public const string Folders = "folders";

    [JsonIgnore]
    public string Label => $"{DescribePath(Path, Description)} — {ModeLabel(Mode)}";

    internal static string DescribePath(string path, string? description) =>
        string.IsNullOrWhiteSpace(description) ? path : $"{description} — {path}";

    public static string ModeLabel(string mode) => mode == All
        ? LocalText.Get("Cała zawartość") : LocalText.Get("Tylko zawartość podfolderów");

    public static CustomFolder Read(CustomFolder folder)
    {
        if (folder is null || folder.Id is not { Length: 39 } || !folder.Id.StartsWith("custom:", StringComparison.Ordinal)
            || !Guid.TryParseExact(folder.Id[7..], "N", out _) || folder.Mode is not (All or Folders))
            throw new InvalidDataException(LocalText.Get("Nieprawidłowy wpis własnego katalogu."));

        return folder with { Path = Normalize(folder.Path), Description = folder.Description?.Trim() };
    }

    public static string Normalize(string path)
    {
        if (path is not { Length: >= 4 } || !char.IsAsciiLetter(path[0]) || path[1] != ':'
            || path[2] is not ('\\' or '/') || path.AsSpan(2).ContainsAny(PathInvalidCharacters))
            throw new InvalidDataException(LocalText.Get("Podaj pełną ścieżkę do folderu na lokalnym dysku."));

        string fullPath = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        if (fullPath.Length <= 3 || fullPath.Length > 32760)
            throw new InvalidDataException(LocalText.Get("Wybierz folder wewnątrz dysku."));
        return fullPath;
    }

    private static readonly char[] PathInvalidCharacters = [':', '<', '>', '"', '|', '?', '*', .. Enumerable.Range(0, 32).Select(value => (char)value)];

    public CleanupLocation Location() =>
        CleanupTargets.Cache(Path, []) with { PreserveTopFolders = Mode == Folders, IsCustom = true };

    internal static void VerifyScope(string path)
    {
        string Get(Environment.SpecialFolder folder) =>
            System.IO.Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(folder));

        string windows = Get(Environment.SpecialFolder.Windows);
        string profile = Get(Environment.SpecialFolder.UserProfile);
        string local = Get(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Get(Environment.SpecialFolder.ApplicationData);
        string programs = Get(Environment.SpecialFolder.ProgramFiles);
        string programsX86 = Get(Environment.SpecialFolder.ProgramFilesX86);
        string common = Get(Environment.SpecialFolder.CommonApplicationData);
        string systemUsers = System.IO.Path.GetDirectoryName(profile) ?? "";
        string appData = System.IO.Path.GetDirectoryName(local) ?? "";

        if (new[] { profile, local, roaming, appData, common, systemUsers }.Any(folder => Inside(folder, path))
            || new[] { programs, programsX86, AppContext.BaseDirectory, System.IO.Path.Combine(roaming, "nvda"),
                System.IO.Path.Combine(roaming, "discord"), System.IO.Path.Combine(roaming, "discordcanary"),
                System.IO.Path.Combine(roaming, "discordptb") }
                .Any(folder => Overlaps(path, folder))
            || Overlaps(path, windows) && !Inside(path, System.IO.Path.Combine(windows, "Temp"))
                && !Inside(path, System.IO.Path.Combine(windows, "SystemTemp"))
            || new[] { "Mozilla", "Google\\Chrome", "Microsoft\\Edge", "Steam\\htmlcache", "axel_productions\\codex_bot",
                "pip\\Cache", "npm-cache\\_cacache", "NuGet\\v3-cache",
                "Packages\\38833FF26BA1D.UnigramPreview_g9c9v27vpyspw\\LocalState",
                "Packages\\TelegramFZ-LLC.Unigram_1vfw5zm9jmzqy\\LocalState" }
                .Any(folder => Overlaps(path, System.IO.Path.Combine(local, folder))))
            throw new IOException(LocalText.Get("Ten folder obejmuje dane chronione lub lokalizację obsługiwaną przez osobną opcję czyszczenia."));
    }

    private static bool Overlaps(string path, string folder) => Inside(path, folder) || Inside(folder, path);

    private static bool Inside(string path, string folder)
    {
        folder = System.IO.Path.TrimEndingDirectorySeparator(folder);
        return path.Length > 0 && folder.Length > 0
            && (path.Equals(folder, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase));
    }
}
