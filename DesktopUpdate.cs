using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrashCleaner;

internal static class DesktopUpdate
{
    private const string StageName = ".trash-cleaner-update";
    private const string Executable = "Trash cleaner.exe";
    private const string Library = "Trash cleaner.dll";
    private const string Archive = "trash-cleaner-windows-x64.zip";
    private const string Owner = "owner";
    private const string Journal = "transaction.json";
    private const string Finished = "finished";
    private static readonly string[] Files = [Executable, Library, "Trash cleaner.deps.json", "Trash cleaner.runtimeconfig.json"];
    private sealed record Transaction(string Version, string[] Before, string[] After);

    public static async Task PrepareAsync(string root, ReleasePackage release)
    {
        string stage = Stage(root);
        if (Directory.Exists(stage))
            throw new IOException("Folder poprzedniej aktualizacji nadal jest zajęty.");
        UpdateStorage.CreateFolder(stage);
        Guid batch = Guid.NewGuid();
        WriteNew(Path.Combine(stage, Owner), batch.ToString("N"));
        try
        {
            string package = Path.Combine(stage, Archive);
            await ReleaseUpdate.DownloadAsync(release, package);
            string incoming = CreateChild(stage, "incoming");
            Extract(package, incoming, release.Version);

            string backup = CreateChild(stage, "backup");
            string helper = CreateChild(stage, "helper");
            string[] oldHashes = new string[Files.Length];
            string[] newHashes = new string[Files.Length];
            for (int index = 0; index < Files.Length; index++)
            {
                string name = Files[index];
                string installed = Path.Combine(root, name);
                oldHashes[index] = UpdateStorage.Hash(installed);
                newHashes[index] = UpdateStorage.Hash(Path.Combine(incoming, name));
                File.Copy(installed, Path.Combine(backup, name));
                File.Copy(installed, Path.Combine(helper, name));
            }

            string ready = Path.Combine(stage, Journal);
            WriteNew(ready + ".tmp", JsonSerializer.Serialize(new Transaction(release.Version, oldHashes, newHashes)));
            File.Move(ready + ".tmp", ready);
        }
        catch
        {
            ArchiveStage(stage);
            throw;
        }
    }

    internal static void Extract(string package, string incoming, string version)
    {
        using ZipArchive archive = ZipFile.OpenRead(package);
        if (archive.Entries.Count != Files.Length)
            throw new InvalidDataException("Paczka Windows ma nieoczekiwany zestaw plików.");
        HashSet<string> expected = new(Files, StringComparer.Ordinal);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (!expected.Remove(entry.FullName) || entry.Length is <= 0 or > 32 * 1024 * 1024)
                throw new InvalidDataException("Paczka Windows zawiera nieoczekiwany plik.");
            using Stream input = entry.Open();
            using FileStream output = new(Path.Combine(incoming, entry.FullName), FileMode.CreateNew);
            byte[] buffer = new byte[65536];
            long remaining = entry.Length;
            while (remaining > 0)
            {
                int read = input.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                if (read == 0)
                    throw new InvalidDataException("Plik w paczce jest niekompletny.");
                output.Write(buffer, 0, read);
                remaining -= read;
            }
            if (input.ReadByte() != -1)
                throw new InvalidDataException("Plik w paczce przekracza deklarowany rozmiar.");
        }
        if (AssemblyName.GetAssemblyName(Path.Combine(incoming, Library)).Version?.ToString(3) != version)
            throw new InvalidDataException("Numer wersji pliku programu różni się od wydania na GitHubie.");
    }

    public static void StartWorker(string root)
    {
        string stage = Stage(root);
        _ = ReadOwner(stage);
        Transaction transaction = ReadTransaction(stage);
        string helper = Path.Combine(stage, "helper");
        VerifyFiles(helper, transaction.Before);
        Launch(Path.Combine(helper, Executable), "--apply-update", Environment.ProcessId.ToString());
    }

    public static int RunWorker(string helper, int parentId)
    {
        int result = 0;
        try
        {
            if (Path.GetFileName(helper) != "helper" || Path.GetDirectoryName(helper) is not string stage
                || Path.GetFileName(stage) != StageName || Path.GetDirectoryName(stage) is not string root)
                throw new InvalidDataException("Nieprawidłowa lokalizacja instalatora aktualizacji.");

            WaitForExit(parentId);
            using Mutex mutex = AcquireMutex(root);
            try
            {
                _ = ReadOwner(stage);
                Transaction transaction = ReadTransaction(stage);
                if (!File.Exists(Path.Combine(stage, Finished)))
                {
                    string backup = Path.Combine(stage, "backup");
                    string incoming = Path.Combine(stage, "incoming");
                    VerifyFiles(backup, transaction.Before);
                    VerifyFiles(incoming, transaction.After);
                    try
                    {
                        ReplaceFiles(root, stage, incoming, transaction.Before, transaction.After);
                    }
                    catch (Exception error)
                    {
                        try
                        {
                            ReplaceFiles(root, stage, backup, transaction.After, transaction.Before);
                        }
                        catch (Exception rollbackError)
                        {
                            throw new IOException($"Aktualizacja i przywracanie plików przerwane. Katalog kopii {backup}. "
                                + $"{error.Message} {rollbackError.Message}", rollbackError);
                        }
                        result = 1;
                        MessageBox.Show($"Przywrócono poprzednią wersję. {error.Message}", "Trash cleaner",
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                    WriteNew(Path.Combine(stage, Finished), result.ToString());
                }
            }

            finally
            {
                mutex.ReleaseMutex();
            }

            Launch(Path.Combine(root, Executable), "--after-update", Environment.ProcessId.ToString());
        }
        catch (Exception error)
        {
            MessageBox.Show($"Nie udało się dokończyć aktualizacji. {error.Message}", "Trash cleaner",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            result = 1;
        }
        return result;
    }

    private static void ReplaceFiles(string root, string stage, string source, string[] previous, string[] desired)
    {
        // Check the whole installation first, so an unrelated local change won't be overwritten.
        string?[] installed = Files.Select(name =>
        {
            string path = Path.Combine(root, name);
            return File.Exists(path) ? UpdateStorage.Hash(path) : null;
        }).ToArray();
        for (int index = 0; index < Files.Length; index++)
        {
            if (installed[index] is string hash && hash != previous[index] && hash != desired[index])
                throw new IOException($"Plik programu zmienił się poza aktualizatorem — {Files[index]}.");
        }

        string pending = CreateChild(stage, "pending");
        for (int index = 0; index < Files.Length; index++)
        {
            if (installed[index] == desired[index])
                continue;
            string name = Files[index];
            string copy = Path.Combine(pending, name);
            if (File.Exists(copy))
            {
                UpdateStorage.RequireOrdinary(copy, directory: false);
                File.Delete(copy);
            }
            File.Copy(Path.Combine(source, name), copy);
            if (UpdateStorage.Hash(copy) != desired[index])
                throw new IOException($"Nie udało się przygotować poprawnego pliku {name}.");
            string target = Path.Combine(root, name);
            if (installed[index] is null)
                File.Move(copy, target);
            else
                File.Replace(copy, target, destinationBackupFileName: null);
        }
        VerifyFiles(root, desired);
    }

    internal static bool RecoverOrArchive(string root)
    {
        string stage = Stage(root);
        if (!Directory.Exists(stage))
            return false;
        _ = ReadOwner(stage);
        if (File.Exists(Path.Combine(stage, Journal)) && !File.Exists(Path.Combine(stage, Finished)))
        {
            StartWorker(root);
            return true;
        }

        ArchiveStage(stage);
        return false;
    }

    private static void ArchiveStage(string stage)
    {
        Guid batch = ReadOwner(stage);
        foreach (string child in new[] { "incoming", "backup", "helper", "pending" })
        {
            string folder = Path.Combine(stage, child);
            if (!Directory.Exists(folder))
                continue;
            UpdateStorage.RequireOrdinary(folder, directory: true);
            foreach (string name in Files)
                ArchiveIfPresent(Path.Combine(folder, name), batch, child + "-");
            Directory.Delete(folder);
        }

        foreach (string name in new[] { Archive, Journal + ".tmp" })
            ArchiveIfPresent(Path.Combine(stage, name), batch);
        // Keep the completion marker until the journal itself has moved.
        ArchiveIfPresent(Path.Combine(stage, Journal), batch);
        ArchiveIfPresent(Path.Combine(stage, Finished), batch);
        ArchiveIfPresent(Path.Combine(stage, Owner), batch);
        Directory.Delete(stage);
    }

    private static void ArchiveIfPresent(string file, Guid batch, string prefix = "")
    {
        if (File.Exists(file))
            UpdateStorage.ArchiveFile(file, batch, prefix);
    }

    private static string Stage(string root) => Path.Combine(root, StageName);

    private static Guid ReadOwner(string stage)
    {
        UpdateStorage.RequireOrdinary(stage, directory: true);
        string path = Path.Combine(stage, Owner);
        UpdateStorage.RequireOrdinary(path, directory: false);
        if (new FileInfo(path).Length != 32 || !Guid.TryParseExact(File.ReadAllText(path), "N", out Guid batch))
            throw new InvalidDataException("Folder aktualizacji ma nieprawidłowy znacznik.");
        return batch;
    }

    private static Transaction ReadTransaction(string stage)
    {
        string path = Path.Combine(stage, Journal);
        UpdateStorage.RequireOrdinary(path, directory: false);
        if (new FileInfo(path).Length > 4096)
            throw new InvalidDataException("Dane aktualizacji są za duże.");
        Transaction? transaction = JsonSerializer.Deserialize<Transaction>(File.ReadAllText(path));
        if (transaction is null || !ReleaseUpdate.IsVersion(transaction.Version)
            || transaction.Before?.Length != Files.Length || transaction.After?.Length != Files.Length)
            throw new InvalidDataException("Brak poprawnych danych aktualizacji.");
        return transaction;
    }

    private static string CreateChild(string parent, string name)
    {
        string path = Path.Combine(parent, name);
        UpdateStorage.CreateFolder(path);
        return path;
    }

    private static void VerifyFiles(string directory, string[] hashes)
    {
        for (int index = 0; index < Files.Length; index++)
        {
            if (!UpdateStorage.Hash(Path.Combine(directory, Files[index])).Equals(hashes[index], StringComparison.Ordinal))
                throw new InvalidDataException($"Nie można zweryfikować pliku {Files[index]}.");
        }
    }

    private static void WriteNew(string path, string value)
    {
        using FileStream output = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(Encoding.UTF8.GetBytes(value));
        output.Flush(flushToDisk: true);
    }

    private static void Launch(string executable, string flag, string value)
    {
        using Process process = Process.Start(new ProcessStartInfo(executable) { ArgumentList = { flag, value } })
            ?? throw new IOException("Nie udało się uruchomić aktualizatora.");
    }

    internal static void WaitForExit(int id)
    {
        try
        {
            using Process process = Process.GetProcessById(id);
            if (!process.WaitForExit(15000))
                throw new IOException("Proces aktualizacji nadal używa plików.");
        }
        catch (ArgumentException)
        {
            // The process has already ended.
        }
    }

    public static Mutex AcquireMutex(string root)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant();
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        Mutex mutex = new(false, $"TrashCleaner-{key}");
        try
        {
            if (mutex.WaitOne(TimeSpan.FromSeconds(2)))
                return mutex;
        }
        catch (AbandonedMutexException)
        {
            return mutex;
        }
        mutex.Dispose();
        throw new IOException("Inne okno Trash cleaner korzysta z tej instalacji.");
    }
}
