using System.Text;

namespace TrashCleaner;

internal static class CleanupIssueLog
{
    internal const string Name = "Trashcleanererror.log";

    internal static string FilePath(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new IOException("Windows nie udostępnił folderu Dokumenty.");
        return Path.Combine(directory, Name);
    }

    internal static string? Append(string notes, bool enabled, Func<string> directory, string source)
    {
        if (!enabled || notes.Length == 0)
            return null;

        try
        {
            string folder = directory();
            string path = FilePath(folder);
            Directory.CreateDirectory(folder);
            byte[] entry = Encoding.UTF8.GetBytes(
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {source}{Environment.NewLine}{notes}{Environment.NewLine}{Environment.NewLine}");
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException("Plik dziennika jest dowiązaniem.");
                    using FileStream file = new(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                    file.Write(entry);
                    return "Uwagi zapisano w dzienniku czyszczenia w Dokumentach.";
                }
                catch (IOException error) when (attempt < 9 && (error.HResult & 0xFFFF) is 32 or 33)
                {
                    Thread.Sleep(100);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return $"Nie udało się zapisać dziennika błędów. {error.Message}";
        }
    }
}
