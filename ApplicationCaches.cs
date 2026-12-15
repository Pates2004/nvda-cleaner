using System.Diagnostics;
using System.Text.RegularExpressions;

namespace TrashCleaner;

internal static partial class ApplicationCaches
{
    private static readonly string[] UnigramPackages =
        ["38833FF26BA1D.UnigramPreview_g9c9v27vpyspw", "TelegramFZ-LLC.Unigram_1vfw5zm9jmzqy"];
    private static readonly string[] UnigramMediaFolders =
        ["animations", "documents", "music", "photos", "profile_photos", "stickers", "temp", "thumbnails",
            "videos", "voice", "video_notes", "wallpapers"];
    private static readonly string[] KodeksikMediaFolders =
        ["photos", "documents", "videos", "music", "animations", "video_notes", "stickers", "thumbnails",
            "profile_photos", "stories", "wallpapers", "notification_sounds"];
    private static readonly string[] AmdShaderFolders =
        ["DX9Cache", "DxCache", "DxcCache", "OglCache", "VkCache"];
    private static readonly string[] FirefoxPackages = ["Mozilla.Firefox_n80bbvh6b1yt2"];
    private static readonly string[] ThunderbirdPackages =
        ["MozillaThunderbird.MZLA_h5892qc0xkpca", "MozillaThunderbird.MozillaThunderbirdRelease_h5892qc0xkpca"];
    private static readonly char[] InvalidPathComponent = Path.GetInvalidFileNameChars();
    private static readonly EnumerationOptions ProfileEnumeration = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false
    };

    public static IEnumerable<CleanupLocation> Resolve(IReadOnlySet<string> selected, string appData,
        Func<string, bool>? processRunning, string? roamingData)
    {
        processRunning ??= IsProcessRunning;
        if (selected.Contains("unigram"))
        {
            Action guard = WhenClosed("Unigram", processRunning, "Unigram", "Telegram");
            foreach (string package in UnigramPackages)
            {
                string state = Path.Combine(appData, "Packages", package, "LocalState");
                foreach (string account in DirectoryNames(state).Where(IsUnigramAccount))
                {
                    foreach (string folder in UnigramMediaFolders)
                        yield return CleanupTargets.Cache(state, [account, folder], guard);
                }
            }
        }

        if (selected.Contains("kodeksik"))
        {
            Action guard = WhenClosed("Kodeksik", processRunning,
                "Kodeksik", "KodeksikHost", "Kodeksik-Porzadki", "Kodeksik-Setup", "telegram-bot-api");
            string bot = Path.Combine(appData, "axel_productions", "codex_bot");
            yield return CleanupTargets.Cache(bot, ["updates"], () =>
            {
                guard();
                if (roamingData is not null)
                    EnsureNoKodeksikUpdate(roamingData);
            }, KodeksikUpdateFile().IsMatch);
            string api = Path.Combine(bot, "bot-api");
            string[] accounts = DirectoryNames(api).Where(name => KodeksikAccount().IsMatch(name)).ToArray();
            if (accounts.Length == 1)
            {
                foreach (string folder in KodeksikMediaFolders)
                {
                    yield return CleanupTargets.Cache(api, [accounts[0], folder], guard,
                        KodeksikMediaFile().IsMatch, Path.Combine(api, "<konto>", folder));
                }
            }
        }

        if (selected.Contains("firefox"))
        {
            foreach (CleanupLocation location in MozillaCaches(appData, roamingData, ["Mozilla", "Firefox"],
                         FirefoxPackages, WhenClosed("Firefox", processRunning, "firefox")))
                yield return location;
        }

        if (selected.Contains("chrome"))
        {
            foreach (var location in Chromium(Path.Combine(appData, "Google", "Chrome", "User Data"),
                         WhenClosed("Google Chrome", processRunning, "chrome")))
                yield return location;
        }

        if (selected.Contains("edge"))
        {
            foreach (var location in Chromium(Path.Combine(appData, "Microsoft", "Edge", "User Data"),
                         WhenClosed("Microsoft Edge", processRunning, "msedge")))
                yield return location;
        }

        if (selected.Contains("thunderbird"))
        {
            foreach (CleanupLocation location in MozillaCaches(appData, roamingData, ["Thunderbird"],
                         ThunderbirdPackages, WhenClosed("Thunderbird", processRunning, "thunderbird")))
                yield return location;
        }

        foreach ((string category, string product) in new[] { ("opera", "Opera Stable"), ("operaGx", "Opera GX Stable") })
        {
            if (!selected.Contains(category))
                continue;
            Action guard = WhenClosed(product, processRunning, "opera", "opera_gx");
            foreach (string? appRoot in new[] { appData, roamingData })
            {
                if (string.IsNullOrEmpty(appRoot))
                    continue;
                string productRoot = Path.Combine(appRoot, "Opera Software", product);
                foreach (CleanupLocation location in ChromiumCache(productRoot, guard, includeLegacy: true)
                    .Concat(Chromium(productRoot, guard, includeLegacy: true)))
                    yield return location;
            }
        }

        if (selected.Contains("brave"))
        {
            foreach (CleanupLocation location in Chromium(Path.Combine(appData, "BraveSoftware", "Brave-Browser", "User Data"),
                         WhenClosed("Brave", processRunning, "brave"), includeLegacy: true))
                yield return location;
        }

        if (selected.Contains("vivaldi"))
        {
            foreach (CleanupLocation location in Chromium(Path.Combine(appData, "Vivaldi", "User Data"),
                         WhenClosed("Vivaldi", processRunning, "vivaldi"), includeLegacy: true))
                yield return location;
        }

        if (selected.Contains("chromeShaders"))
        {
            foreach (CleanupLocation location in ChromiumShaders(Path.Combine(appData, "Google", "Chrome", "User Data"),
                         WhenClosed("Google Chrome", processRunning, "chrome")))
                yield return location;
        }

        if (selected.Contains("edgeShaders"))
        {
            foreach (CleanupLocation location in ChromiumShaders(Path.Combine(appData, "Microsoft", "Edge", "User Data"),
                         WhenClosed("Microsoft Edge", processRunning, "msedge")))
                yield return location;
        }

        if (selected.Contains("steam"))
        {
            foreach (var location in Chromium(Path.Combine(appData, "Steam", "htmlcache"),
                         WhenClosed("Steam", processRunning, "steam", "steamwebhelper")))
                yield return location;
        }

        if (selected.Contains("discord") && !string.IsNullOrEmpty(roamingData))
        {
            foreach ((string folder, string process) in new[] {
                ("discord", "Discord"), ("discordcanary", "DiscordCanary"), ("discordptb", "DiscordPTB")
            })
            {
                foreach (CleanupLocation location in ChromiumCache(Path.Combine(roamingData, folder),
                             WhenClosed(process, processRunning, process)))
                    yield return location;
            }
        }

        if (selected.Contains("amdShaders"))
        {
            foreach (string folder in AmdShaderFolders)
                yield return CleanupTargets.Cache(appData, ["AMD", folder]);
        }

        if (selected.Contains("pip"))
        {
            Action guard = WhenClosed("pip", processRunning, "pip", "pip3", "python", "pythonw");
            foreach (string folder in new[] { "http", "http-v2", "wheels" })
                yield return CleanupTargets.Cache(appData, ["pip", "Cache", folder], guard);
        }

        if (selected.Contains("npm"))
        {
            yield return CleanupTargets.Cache(appData, ["npm-cache", "_cacache"],
                WhenClosed("npm", processRunning, "npm", "node"));
        }

        if (selected.Contains("nuget"))
        {
            yield return CleanupTargets.Cache(appData, ["NuGet", "v3-cache"],
                WhenClosed("NuGet", processRunning, "dotnet", "MSBuild", "nuget", "devenv", "VBCSCompiler"));
        }

        if (selected.Contains("packageTemp"))
        {
            string packages = Path.Combine(appData, "Packages");
            foreach (string package in DirectoryNames(packages).Where(name => PackageFamily().IsMatch(name)))
                yield return CleanupTargets.Cache(packages, [package, "TempState"]);
        }
    }

    private static IEnumerable<CleanupLocation> MozillaCaches(string local, string? roaming, string[] appPath,
        string[] packages, Action guard)
    {
        var installations = new List<(string Local, string? Roaming)>
        {
            (Path.Combine([local, .. appPath]),
                Path.IsPathFullyQualified(roaming ?? "") ? Path.Combine([roaming!, .. appPath]) : null)
        };
        foreach (string package in packages)
        {
            string packageCache = Path.Combine(local, "Packages", package, "LocalCache");
            installations.Add((Path.Combine([packageCache, "Local", .. appPath]),
                Path.Combine([packageCache, "Roaming", .. appPath])));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (localRoot, roamingRoot) in installations)
        {
            foreach (var (profile, external) in MozillaProfiles(localRoot, roamingRoot))
            {
                string cache = Path.Combine(profile, "cache2");
                if (!IsOrdinary(cache, directory: true) || !seen.Add(cache))
                    continue;

                foreach (string folder in new[] { "entries", "doomed" })
                    yield return CleanupTargets.Cache(cache, [folder], guard) with { IsCustom = external };
                yield return CleanupTargets.Cache(cache, [], guard, IsMozillaCacheIndex) with
                {
                    IsCustom = external, Description = LocalText.Get("Indeks cache")
                };
            }
        }
    }

    private static IEnumerable<(string Profile, bool External)> MozillaProfiles(string local, string? roaming)
    {
        foreach (string root in roaming is null ? [local] : new[] { local, roaming })
        {
            string profiles = Path.Combine(root, "Profiles");
            foreach (string name in DirectoryNames(profiles))
                yield return (Path.Combine(profiles, name), false);
        }
        if (roaming is null)
            yield break;

        foreach (var (path, relative) in ReadMozillaProfilePaths(Path.Combine(roaming, "profiles.ini")))
        {
            if (relative)
            {
                if (!Path.IsPathRooted(path) && path.Split('\\', '/').All(part => part.Length != 0
                        && !part.EndsWith('.') && !part.EndsWith(' ') && part.AsSpan().IndexOfAny(InvalidPathComponent) < 0))
                    yield return (Path.Combine(local, path).Replace('/', '\\'), false);
            }
            else if (ExternalMozillaProfile(path) is string profile)
            {
                yield return (profile, true);
            }
        }
    }

    private static IEnumerable<(string Path, bool Relative)> ReadMozillaProfilePaths(string file)
    {
        const int maxLength = 128 * 1024;
        if (!IsOrdinary(file, directory: false))
            yield break;

        char[] buffer = new char[maxLength + 1];
        int length;
        try
        {
            using StreamReader reader = File.OpenText(file);
            length = reader.ReadBlock(buffer, 0, buffer.Length);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        if (length > maxLength)
            yield break;

        using StringReader ini = new(new string(buffer, 0, length));
        bool profileSection = false;
        string? path = null;
        string? relative = null;
        while (true)
        {
            string? line = ini.ReadLine()?.Trim();
            if (line is null || line.StartsWith('['))
            {
                if (profileSection && !string.IsNullOrEmpty(path) && relative is "0" or "1")
                    yield return (path, relative == "1");
                if (line is null)
                    yield break;
                profileSection = MozillaProfileSection().IsMatch(line);
                path = null;
                relative = null;
            }
            else if (profileSection && line.StartsWith("Path=", StringComparison.Ordinal))
            {
                path = line[5..];
            }
            else if (profileSection && line.StartsWith("IsRelative=", StringComparison.Ordinal))
            {
                relative = line[11..];
            }
        }
    }

    private static string? ExternalMozillaProfile(string path)
    {
        try
        {
            string profile = CustomFolder.Normalize(path);
            return IsOrdinary(Path.Combine(profile, "prefs.js"), directory: false) ? profile : null;
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or IOException)
        {
            return null;
        }
    }

    private static bool IsOrdinary(string path, bool directory)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            return !attributes.HasFlag(FileAttributes.ReparsePoint) && attributes.HasFlag(FileAttributes.Directory) == directory;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsMozillaCacheIndex(string name) =>
        name.Equals("index", StringComparison.OrdinalIgnoreCase)
        || name.Equals("index.log", StringComparison.OrdinalIgnoreCase)
        || name.Equals("index.tmp", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<CleanupLocation> Chromium(string profiles, Action guard, bool includeLegacy = false)
    {
        foreach (string profile in DirectoryNames(profiles).Where(name => ChromiumProfile().IsMatch(name)))
        {
            foreach (CleanupLocation location in ChromiumCache(Path.Combine(profiles, profile), guard, includeLegacy))
                yield return location;
        }
    }

    private static IEnumerable<CleanupLocation> ChromiumCache(string profile, Action guard, bool includeLegacy = false)
    {
        yield return CleanupTargets.Cache(profile, includeLegacy ? ["Cache"] : ["Cache", "Cache_Data"], guard);
        yield return CleanupTargets.Cache(profile, ["Code Cache"], guard);
        yield return CleanupTargets.Cache(profile, ["GPUCache"], guard);
    }

    private static IEnumerable<CleanupLocation> ChromiumShaders(string userData, Action guard)
    {
        yield return CleanupTargets.Cache(userData, ["ShaderCache"], guard);
        yield return CleanupTargets.Cache(userData, ["GrShaderCache"], guard);
        yield return CleanupTargets.Cache(userData, ["GraphiteDawnCache"], guard);
        yield return CleanupTargets.Cache(userData, ["GPUPersistentCache", "DawnGraphiteCache"], guard);
        yield return CleanupTargets.Cache(userData, ["GPUPersistentCache", "GPUCache"], guard);

        foreach (string profile in DirectoryNames(userData).Where(name => ChromiumProfile().IsMatch(name)))
        {
            yield return CleanupTargets.Cache(userData, [profile, "DawnGraphiteCache"], guard);
            yield return CleanupTargets.Cache(userData, [profile, "DawnWebGPUCache"], guard);
        }
    }

    private static string[] DirectoryNames(string parent)
    {
        try
        {
            return Directory.EnumerateDirectories(parent, "*", ProfileEnumeration)
                .Select(path => Path.GetFileName(path)).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool IsUnigramAccount(string name) =>
        name.Length > 0 && name.All(char.IsAsciiDigit);

    private static Action WhenClosed(string label, Func<string, bool> processRunning, params string[] names) =>
        () =>
        {
            if (names.Any(processRunning))
                throw new IOException(LocalText.Format($"Pominięto pamięć podręczną. {label} jest w użyciu."));
        };

    private static bool IsProcessRunning(string name)
    {
        Process[] processes = Process.GetProcessesByName(name);
        foreach (Process process in processes)
            process.Dispose();
        return processes.Length != 0;
    }

    private static void EnsureNoKodeksikUpdate(string roamingData)
    {
        string update = Path.Combine(roamingData, "axel_productions", "codex_bot", "instalacja-wydania.json");
        try
        {
            File.GetAttributes(update);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return;
        }

        throw new IOException(LocalText.Get("Pominięto pamięć podręczną. Kodeksik ma rozpoczętą aktualizację."));
    }

    [GeneratedRegex(@"\A(?:Default|Profile [0-9]+|Guest Profile)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChromiumProfile();

    [GeneratedRegex(@"\A\[Profile[0-9]+\]\z", RegexOptions.CultureInvariant)]
    private static partial Regex MozillaProfileSection();

    [GeneratedRegex(@"\A[A-Za-z0-9.-]+_[a-z0-9]{13}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackageFamily();

    [GeneratedRegex(@"\A[0-9]+~[a-zA-Z0-9_-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex KodeksikAccount();

    [GeneratedRegex(@"\A(?:kodeksik-[a-f0-9]{64}\.exe|uszkodzone-[a-f0-9]{32}\.bin|(?:kodeksik-pobieranie-|tmp)[a-z0-9_]{8})\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex KodeksikUpdateFile();

    [GeneratedRegex(@"\Afile_[0-9]+(?:_[0-9a-fA-F]{6})?(?:\.[a-zA-Z0-9][a-zA-Z0-9_+-]{0,31})?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex KodeksikMediaFile();
}
