using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrashCleaner;

internal sealed record ReleasePackage(string Version, string Name, long Size, string Digest, Uri Url, string Notes = "");

internal static partial class ReleaseUpdate
{
    private const long RepositoryId = 1492772534;
    private const string Repository = "Pates2004/nvda-cleaner";
    private const string PreviousRepository = "Pates2004/trash-cleaner";
    private const int MaxPackageBytes = 32 * 1024 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        MaxResponseContentBufferSize = 1024 * 1024
    };
    public static string CurrentVersion { get; } = typeof(ReleaseUpdate).Assembly.GetName().Version!.ToString(3);

    static ReleaseUpdate()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"TrashCleaner/{CurrentVersion}");
    }

    [GeneratedRegex(@"\A(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\.(?:0|[1-9][0-9]{0,8})\z")]
    private static partial Regex NumericVersion();

    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DigestFormat();

    public static bool IsVersion(string value) => NumericVersion().IsMatch(value);

    public static string AddonName(string version) => $"trashCleaner-{version}.nvda-addon";

    public static async Task<ReleasePackage?> CheckAsync(bool addon)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        using HttpRequestMessage request = new(HttpMethod.Get, $"https://api.github.com/repositories/{RepositoryId}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
        using HttpResponseMessage response = await Http.SendAsync(request, timeout.Token);
        if (response.StatusCode == HttpStatusCode.TooManyRequests
            || (response.StatusCode == HttpStatusCode.Forbidden
                && response.Headers.TryGetValues("X-RateLimit-Remaining", out IEnumerable<string>? rate)
                && rate.Contains("0")))
            throw new HttpRequestException(LocalText.Get("GitHub chwilowo ograniczył liczbę zapytań. Spróbuj ponownie później."));
        response.EnsureSuccessStatusCode();
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(timeout.Token));
        return FindPackage(document.RootElement, addon);
    }

    internal static ReleasePackage? FindPackage(JsonElement release, bool addon)
    {
        string tag = release.GetProperty("tag_name").GetString() ?? "";
        if (!tag.StartsWith('v') || !IsVersion(tag[1..]) || release.GetProperty("draft").GetBoolean()
            || release.GetProperty("prerelease").GetBoolean())
            throw new InvalidDataException(LocalText.Get("GitHub zwrócił nieprawidłowe wydanie."));

        string version = tag[1..];
        if (Version.Parse(version) <= Version.Parse(CurrentVersion))
            return null;

        string notes = release.TryGetProperty("body", out JsonElement body) && body.ValueKind == JsonValueKind.String
            ? ReleaseNotes(body.GetString()!) : "";
        if (notes.Length > 1200)
            notes = notes[..1200].TrimEnd() + "…";

        string name = addon ? AddonName(version) : "trash-cleaner-windows-x64.zip";
        string assetPath = $"releases/download/{tag}/{name}";
        string currentUrl = $"https://github.com/{Repository}/{assetPath}";
        string previousUrl = $"https://github.com/{PreviousRepository}/{assetPath}";
        ReleasePackage? result = null;
        foreach (JsonElement asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != name)
                continue;
            long size = asset.GetProperty("size").GetInt64();
            string digest = asset.GetProperty("digest").GetString() ?? "";
            string url = asset.GetProperty("browser_download_url").GetString() ?? "";
            if (result is not null || size is <= 0 or > MaxPackageBytes || !DigestFormat().IsMatch(digest)
                || asset.GetProperty("state").GetString() != "uploaded"
                || (url != currentUrl && url != previousUrl))
                throw new InvalidDataException(LocalText.Get("GitHub zwrócił nieprawidłowe dane paczki."));
            result = new(version, name, size, digest[7..], new Uri(url), notes);
        }

        return result ?? throw new InvalidDataException(LocalText.Format($"W wydaniu {version} brakuje paczki {name}."));
    }

    private static string ReleaseNotes(string body)
    {
        const string polish = "## Polski";
        const string english = "## English";
        string notes = body.ReplaceLineEndings("\n").Trim();
        if (!notes.StartsWith(polish + "\n", StringComparison.Ordinal))
            return notes;

        int split = notes.IndexOf("\n" + english + "\n", StringComparison.Ordinal);
        return (split < 0 ? notes[polish.Length..]
            : LocalText.IsEnglish ? notes[(split + english.Length + 2)..]
            : notes[polish.Length..split]).Trim();
    }

    public static async Task DownloadAsync(ReleasePackage package, string destination)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(45));
        using HttpResponseMessage response = await OpenDownloadAsync(package.Url, timeout.Token);
        if (response.Content.Headers.ContentLength is long length && length != package.Size)
            throw new InvalidDataException(LocalText.Get("Rozmiar paczki na serwerze różni się od opisu wydania."));

        await using Stream input = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        long received = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, timeout.Token)) > 0)
        {
            received += read;
            if (received > package.Size)
                throw new InvalidDataException(LocalText.Get("Paczka przekracza rozmiar podany na GitHubie."));
            hash.AppendData(buffer.AsSpan(0, read));
            await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
        }
        if (received != package.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(package.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(LocalText.Get("Rozmiar lub suma SHA-256 paczki różni się od wydania na GitHubie."));
    }

    private static async Task<HttpResponseMessage> OpenDownloadAsync(Uri uri, CancellationToken token)
    {
        for (int redirect = 0; redirect < 4; redirect++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length > 0
                || uri.Host is not ("github.com" or "release-assets.githubusercontent.com"))
                throw new InvalidDataException(LocalText.Get("Paczka została przekierowana poza serwery wydań GitHuba."));
            HttpResponseMessage response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.OK)
                return response;
            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)
                    || response.Headers.Location is not Uri location)
                    throw new HttpRequestException(LocalText.Format($"Serwer paczki zwrócił HTTP {(int)response.StatusCode}."));
                uri = new Uri(uri, location);
            }
        }
        throw new HttpRequestException(LocalText.Get("Zbyt wiele przekierowań podczas pobierania paczki."));
    }

    public static async Task<object> DownloadAddonAsync(string version, string digest)
    {
        ReleasePackage package = await CheckAsync(addon: true)
            ?? throw new InvalidDataException(LocalText.Get("Aktualizacja nie jest już dostępna."));
        if (package.Version != version || !package.Digest.Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(LocalText.Get("Wydanie zmieniło się od sprawdzenia. Sprawdź aktualizacje ponownie."));

        Guid token = Guid.NewGuid();
        string folder = AddonStage(token);
        UpdateStorage.CreateFolder(folder);
        string file = Path.Combine(folder, package.Name);
        try
        {
            await DownloadAsync(package, file);
            return new { Path = file, Token = token.ToString("N") };
        }
        catch
        {
            ArchiveAddon(version, token);
            throw;
        }
    }

    public static void ArchiveAddon(string version, Guid token)
    {
        if (!IsVersion(version))
            throw new InvalidDataException(LocalText.Get("Nieprawidłowy numer wersji dodatku."));
        string folder = AddonStage(token);
        UpdateStorage.RequireOrdinary(folder, directory: true);
        string file = Path.Combine(folder, AddonName(version));
        if (File.Exists(file))
            UpdateStorage.ArchiveFile(file, Guid.NewGuid());
        Directory.Delete(folder);
    }

    private static string AddonStage(Guid token) => Path.Combine(Path.GetTempPath(), $"TrashCleaner-update-{token:N}");
}

internal static class UpdateStorage
{
    public static void RequireOrdinary(string path, bool directory)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new IOException(LocalText.Get("Nieprawidłowy plik lub katalog aktualizacji."));
        for (string? parent = Path.GetDirectoryName(Path.GetFullPath(path)); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (File.GetAttributes(parent).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(LocalText.Get("Ścieżka aktualizacji zawiera dowiązanie."));
        }
    }

    public static void CreateFolder(string folder)
    {
        if (Path.GetDirectoryName(folder) is string parent)
            RequireOrdinary(parent, directory: true);
        Directory.CreateDirectory(folder);
        RequireOrdinary(folder, directory: true);
    }

    public static string Hash(string path)
    {
        RequireOrdinary(path, directory: false);
        using FileStream input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    public static void ArchiveFile(string file, Guid batch, string prefix = "")
    {
        RequireOrdinary(file, directory: false);
        string drive = Directory.Exists(@"D:\work\Trash") ? @"D:\" : Path.GetPathRoot(Environment.SystemDirectory)!;
        string folder = drive;
        foreach (string part in new[] { "work", "Trash", "Trash", "Aktualizacje", batch.ToString("N", CultureInfo.InvariantCulture) })
        {
            folder = Path.Combine(folder, part);
            CreateFolder(folder);
        }
        File.Move(file, Path.Combine(folder, prefix + Path.GetFileName(file)));
    }
}
