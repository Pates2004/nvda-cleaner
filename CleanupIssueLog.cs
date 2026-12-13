using System.Text;

namespace TrashCleaner;

internal sealed class CleanupIssueLog(string notes, Func<string> directory, string source, DateTimeOffset completedAt)
{
    private const string Name = "Trashcleanererror.log";
    public bool CanSave => !saved && notes.Length > 0;
    public string? Status { get; private set; }
    private bool saved;

    internal static string FilePath(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new IOException(LocalText.Get("Windows nie udostępnił folderu Dokumenty."));
        return Path.Combine(directory, Name);
    }

    public void Save()
    {
        if (!CanSave)
            return;

        try
        {
            string folder = directory();
            string path = FilePath(folder);
            Directory.CreateDirectory(folder);
            byte[] entry = Encoding.UTF8.GetBytes(
                $"[{completedAt:yyyy-MM-dd HH:mm:ss zzz}] {source}{Environment.NewLine}{notes}{Environment.NewLine}{Environment.NewLine}");
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException(LocalText.Get("Plik dziennika jest dowiązaniem."));
                    using (FileStream file = new(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                        file.Write(entry);
                    saved = true;
                    Status = LocalText.Get("Uwagi zapisano w dzienniku czyszczenia w Dokumentach.");
                    return;
                }
                catch (IOException error) when (attempt < 9 && (error.HResult & 0xFFFF) is 32 or 33)
                {
                    Thread.Sleep(100);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = LocalText.Format($"Nie udało się zapisać dziennika błędów. {LocalText.Error(error)}");
        }
    }
}
