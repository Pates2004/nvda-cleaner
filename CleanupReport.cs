using System.Globalization;

namespace TrashCleaner;

internal sealed class CleanupReport(CleanupResult cleanup, Issues scanIssues, string directory, DateTimeOffset completedAt)
{
    public string? SavedPath { get; private set; }
    public string? Status { get; private set; }

    public static string DocumentsPath() =>
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify);

    public async Task SaveAsync()
    {
        if (SavedPath is not null)
            return;

        try
        {
            SavedPath = await Task.Run(WriteReport);
            Status = LocalText.Format($"Raport zapisano w pliku {SavedPath}.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = LocalText.Format($"Nie udało się zapisać raportu. {LocalText.Error(error)}");
        }
    }

    private string WriteReport()
    {
        if (string.IsNullOrEmpty(directory))
            throw new IOException(LocalText.Get("Windows nie udostępnił folderu Dokumenty."));

        Directory.CreateDirectory(directory);
        string timestamp = completedAt.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        string stem = $"cleanupreport-{timestamp}";
        string temporary = Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}.tmp");
        bool ownsTemporary = false;
        try
        {
            using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemporary = true;
                using StreamWriter writer = new(output);
                writer.WriteLine(LocalText.Format($"Raport czyszczenia — {completedAt:yyyy-MM-dd HH:mm:ss zzz}"));
                writer.WriteLine(ReportText.CleanupAnnouncement(cleanup, scanIssues));
                writer.WriteLine();
                writer.WriteLine(ReportText.Cleanup(cleanup, scanIssues).TrimEnd());
                writer.WriteLine();
                writer.WriteLine(LocalText.Get("Elementy usunięte trwale"));
                if (cleanup.Details is not { Items.Count: > 0 } details)
                    writer.WriteLine(LocalText.Get("Brak usuniętych elementów."));
                else
                {
                    foreach (RemovedItem item in details.Items)
                    {
                        writer.WriteLine(item.IsDirectory ? LocalText.Format($"Folder — {item.Path}")
                            : LocalText.Format($"Plik — {item.Path} — {item.Bytes} B"));
                    }
                }
            }

            for (int suffix = 1; ; suffix++)
            {
                string file = Path.Combine(directory, suffix == 1 ? $"{stem}.txt" : $"{stem}-{suffix}.txt");
                try
                {
                    File.Move(temporary, file);
                    ownsTemporary = false;
                    return file;
                }
                catch (IOException error) when ((error.HResult & 0xFFFF) is 80 or 183)
                {
                    // Keep the earlier report when two operations finish in the same second.
                }
            }
        }
        finally
        {
            if (ownsTemporary)
                File.Delete(temporary);
        }
    }
}
