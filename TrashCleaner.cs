using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using static TrashCleaner.WindowsFiles;

namespace TrashCleaner;

internal readonly record struct Counts(long Files, long Folders, long Bytes)
{
    public bool HasEntries => Files != 0 || Folders != 0;

    public static Counts operator +(Counts left, Counts right) =>
        new(left.Files + right.Files, left.Folders + right.Folders, left.Bytes + right.Bytes);
}

internal sealed class Issues
{
    public List<string> Details { get; } = [];
    public int Count => Details.Count;

    public void Add(string path, string message) => Details.Add($"{path} — {message}");

    public void Add(string path, Exception error) => Add(path, LocalText.Error(error).TrimEnd());
}

internal sealed class Entry(string name, Metadata metadata, bool canRemove, string? brokenJunctionTarget = null)
{
    public string Name { get; } = name;
    public Metadata Metadata { get; } = metadata;
    public bool CanRemove { get; set; } = canRemove;
    public string? BrokenJunctionTarget { get; } = brokenJunctionTarget;
    public List<Entry>? Children { get; } = metadata.IsDirectory && brokenJunctionTarget is null ? [] : null;
}

internal sealed record DrivePlan(
    CleanupLocation Location, Metadata[] Anchors, Entry Root, Counts Total, Counts Removable, long PreservedFolders)
{
    public string Path => Location.Path;
    public Issues ScanIssues { get; init; } = new();
}

internal sealed record ScanResult(List<DrivePlan> Drives, Issues Issues)
{
    public bool CanRepairPermissions => Drives.Any(plan => plan.Removable.Files > 0 && plan.Location.AllowsPermissionRepair);

    public ScanResult SelectLocations(IEnumerable<int> indices)
    {
        HashSet<int> seen = [];
        List<DrivePlan> selected = [];
        Issues warnings = new();
        foreach (int index in indices)
        {
            if (index < 0 || index >= Drives.Count || !Drives[index].Removable.HasEntries || !seen.Add(index))
                throw new InvalidDataException(LocalText.Get("Wybór miejsc nie pasuje do zeskanowanego planu."));
            DrivePlan plan = Drives[index];
            selected.Add(plan);
            warnings.Details.AddRange(plan.ScanIssues.Details);
        }

        return new(selected, warnings);
    }
}
internal sealed record CleanupResult(List<(string Path, Counts Removed)> Drives, Issues Issues)
{
    public CleanupDetails? Details { get; init; }
}

internal readonly record struct RemovedItem(string Path, bool IsDirectory, long Bytes);

internal sealed class CleanupDetails
{
    public List<RemovedItem> Items { get; } = [];
    public long? EstimatedFreedBytes { get; private set; } = 0;

    public void Add(string path, Metadata metadata, long? freedBytes)
    {
        Items.Add(new(path, metadata.IsDirectory, metadata.Length));
        EstimatedFreedBytes += freedBytes;
    }
}

internal static class Cleaner
{
    private const int MaxSharingRetries = 4;
    private const int SharingRetryDelayMs = 250;

    public static ScanResult Scan(IEnumerable<string> drivePaths) => ScanLocations(CleanupTargets.TrashOnDrives(drivePaths));

    public static ScanResult ScanLocations(IEnumerable<CleanupLocation> locations, bool repairPermissions = false)
    {
        List<DrivePlan> drives = [];
        Issues issues = new();
        HashSet<FileKey> scannedRoots = [];
        HashSet<string> reservedPaths = new(StringComparer.OrdinalIgnoreCase);
        List<(CleanupLocation Location, Metadata[] Anchors)> roots = [];

        foreach (CleanupLocation location in locations)
        {
            try
            {
                using DirectoryChain chain = new(location);
                reservedPaths.Add(location.Path);
                if (scannedRoots.Add(chain.Metadata[^1].Key))
                    roots.Add((location, chain.Metadata));
            }
            catch (Win32Exception error) when (IsMissing(error) || error.NativeErrorCode == 21)
            {
                // Missing optional roots do not affect the rest of the scan.
            }
            catch (Exception error) when (IsFileError(error))
            {
                issues.Add(location.Path, error);
            }
        }

        foreach (var (location, anchors) in roots)
        {
            Issues locationIssues = new();
            try
            {
                using DirectoryChain chain = new(location, anchors);
                string? physical = location.Exclusions.HasPaths ? DirectoryPath(chain.Last) : null;
                if (physical is not null && (location.Exclusions.Covers(physical)
                    || location.Exclusions.Covers(location.PhysicalPath)))
                    continue;
                location.EnsureAvailable?.Invoke();
                Entry root = new(location.Components[^1], anchors[^1], canRemove: false);
                var (total, removable, preservedFolders) = ScanTree(root, chain.Last, location,
                    physical, scannedRoots, reservedPaths, locationIssues, repairPermissions && location.AllowsPermissionRepair);
                drives.Add(new(location, chain.Metadata, root, total, removable, preservedFolders) { ScanIssues = locationIssues });
            }
            catch (Win32Exception error) when (IsMissing(error) || error.NativeErrorCode == 21)
            {
                // A drive can disappear between binding and scanning.
            }
            catch (Exception error) when (IsFileError(error))
            {
                locationIssues.Add(location.Path, error);
            }
            finally
            {
                issues.Details.AddRange(locationIssues.Details);
            }
        }

        return new(drives, issues);
    }

    public static string ValidateCustomFolder(CustomFolder folder)
    {
        using DirectoryChain chain = new(CustomFolder.Read(folder).Location());
        return chain.CustomPath!;
    }

    private static (Counts Total, Counts Removable, long PreservedFolders) ScanTree(
        Entry root, SafeFileHandle trash, CleanupLocation location, string? physicalRoot, HashSet<FileKey> scannedRoots,
        HashSet<string> reservedPaths, Issues issues, bool repairPermissions)
    {
        Tally total = new();
        Tally removable = new();
        long preservedFolders = 0;
        Stack<ScanFrame> pending = new();
        try
        {
            long cutoff = location.MinimumAgeDays == 0 ? long.MaxValue
                : DateTime.UtcNow.AddDays(-location.MinimumAgeDays).ToFileTimeUtc();
            pending.Push(new(root, trash, location.Path, physicalRoot, ReadDirectory(trash)));
            while (pending.TryPeek(out ScanFrame? frame))
            {
                if (frame.Index == frame.Names.Count)
                {
                    pending.Pop().Handle.Dispose();
                    if (pending.TryPeek(out ScanFrame? parent))
                    {
                        if (frame.Entry.CanRemove && CanOpenForRemoval(parent.Handle, frame.Entry, frame.Path, issues))
                            removable.AddDirectory();
                        else
                        {
                            frame.Entry.CanRemove = false;
                            parent.Entry.CanRemove = false;
                        }
                    }

                    continue;
                }

                var (name, isDirectory) = frame.Names[frame.Index++];
                if (location.DirectFileFilter is { } filter && (isDirectory || !filter(name)))
                    continue;

                string path = Path.Combine(frame.Path, name);
                string? physical = frame.Physical is null ? null : Path.Combine(frame.Physical, name);
                if (physical is not null && location.Exclusions.Contains(physical))
                {
                    frame.Entry.CanRemove = false;
                    continue;
                }
                SafeFileHandle? handle = null;
                try
                {
                    handle = OpenChild(frame.Handle, name, isDirectory);
                    Metadata metadata = ReadMetadata(handle);
                    if (metadata.IsDirectory != isDirectory)
                        throw new IOException(LocalText.Get("Typ elementu zmienił się podczas sprawdzania."));

                    // A separately selected nested location keeps its own scope and guards.
                    if (metadata.IsDirectory && (scannedRoots.Contains(metadata.Key) || reservedPaths.Contains(path)))
                    {
                        frame.Entry.CanRemove = false;
                        continue;
                    }

                    total.Add(metadata);
                    bool withinScope = !location.PreserveTopFolders || pending.Count > 1;
                    if (isDirectory && !withinScope)
                        preservedFolders++;

                    string? brokenJunctionTarget = null;
                    if (metadata.IsReparsePoint)
                    {
                        if (isDirectory && withinScope && location.RemoveBrokenJunctions)
                            brokenJunctionTarget = ReadBrokenJunctionTarget(handle);
                        if (brokenJunctionTarget is null)
                        {
                            frame.Entry.CanRemove = false;
                            issues.Add(path, LocalText.Get("Pominięto dowiązanie lub inny punkt ponownej analizy."));
                            continue;
                        }
                    }

                    bool oldEnough = metadata.Created <= cutoff && metadata.LastWrite <= cutoff;
                    bool canRemove = withinScope && oldEnough && (location.DirectFileFilter is null || metadata.LinkCount == 1);
                    if (isDirectory && brokenJunctionTarget is null)
                    {
                        List<(string, bool)> names = ReadDirectory(handle);
                        Entry directory = new(name, metadata, canRemove);
                        frame.Entry.Children!.Add(directory);
                        pending.Push(new(directory, handle, path, physical, names));
                        handle = null;
                    }
                    else if (canRemove)
                    {
                        handle.Dispose();
                        handle = null;
                        Entry candidate = new(name, metadata, canRemove: true, brokenJunctionTarget);
                        if (CanOpenForRemoval(frame.Handle, candidate, path, issues, repairPermissions))
                        {
                            frame.Entry.Children!.Add(candidate);
                            removable.Add(metadata);
                        }
                        else
                            frame.Entry.CanRemove = false;
                    }
                    else
                    {
                        frame.Entry.CanRemove = false;
                    }
                }
                catch (Exception error) when (IsFileError(error))
                {
                    frame.Entry.CanRemove = false;
                    issues.Add(path, error);
                }
                finally
                {
                    handle?.Dispose();
                }
            }
        }
        finally
        {
            while (pending.TryPop(out ScanFrame? frame))
                frame.Handle.Dispose();
        }

        return (total.Counts, removable.Counts, preservedFolders);
    }

    private static bool CanOpenForRemoval(SafeFileHandle parent, Entry entry, string path, Issues issues,
        bool repairPermissions = false)
    {
        try
        {
            using SafeFileHandle handle = OpenChild(parent, entry.Name, entry.Metadata.IsDirectory, forDelete: true);
            _ = VerifyForRemoval(handle, entry);
            return true;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 5 && repairPermissions &&
            !entry.Metadata.IsDirectory && entry.Metadata.LinkCount == 1 &&
            CanRetryOwnedFilePermission(parent, entry.Name, entry.Metadata))
        {
            return true;
        }
        catch (Exception error) when (IsFileError(error))
        {
            issues.Add(path, error);
            return false;
        }
    }

    public static CleanupResult Clean(ScanResult scan) => Clean(scan, repairPermissions: false);

    internal static CleanupResult Clean(ScanResult scan, bool repairPermissions) => CleanCore(scan, null, repairPermissions);

    public static CleanupResult CleanWithDetails(ScanResult scan) => CleanWithDetails(scan, repairPermissions: false);

    internal static CleanupResult CleanWithDetails(ScanResult scan, bool repairPermissions) => CleanCore(scan, new(), repairPermissions);

    private static CleanupResult CleanCore(ScanResult scan, CleanupDetails? details, bool repairPermissions)
    {
        Issues issues = new();
        List<(string Path, Counts Removed)> drives = [];
        int sharingRetries = MaxSharingRetries;
        foreach (DrivePlan plan in scan.Drives.Where(plan => plan.Removable.HasEntries))
        {
            Tally removed = new();
            try
            {
                plan.Location.EnsureAvailable?.Invoke();
                using DirectoryChain chain = new(plan.Location, plan.Anchors);
                CleanTree(plan, chain.Last, removed, issues, details, ref sharingRetries,
                    repairPermissions && plan.Location.AllowsPermissionRepair);
            }
            catch (Exception error) when (IsFileError(error))
            {
                issues.Add(plan.Path, error);
            }

            drives.Add((plan.Path, removed.Counts));
        }

        return new(drives, issues) { Details = details };
    }

    private static void CleanTree(DrivePlan plan, SafeFileHandle trash, Tally removed, Issues issues, CleanupDetails? details,
        ref int sharingRetries, bool repairPermissions)
    {
        Stack<CleanupFrame> pending = new();
        pending.Push(new(plan.Root, trash, plan.Path, RemoveDirectory: false));
        try
        {
            while (pending.TryPeek(out CleanupFrame? frame))
            {
                List<Entry> children = frame.Entry.Children!;
                if (frame.Index == children.Count)
                {
                    pending.Pop().Handle.Dispose();
                    if (pending.TryPeek(out CleanupFrame? parent))
                    {
                        if (frame.RemoveDirectory && !frame.ChildRemains)
                            parent.ChildRemains |= !Remove(parent.Handle, frame.Entry, frame.Path, removed, issues, details,
                                plan.Location, ref sharingRetries);
                        else
                            parent.ChildRemains = true;
                    }

                    continue;
                }

                Entry entry = children[frame.Index++];
                string path = Path.Combine(frame.Path, entry.Name);
                if (entry.Children is null)
                {
                    frame.ChildRemains |= !Remove(frame.Handle, entry, path, removed, issues, details,
                        plan.Location, ref sharingRetries, repairPermissions);
                }
                else if (entry.CanRemove || entry.Children.Count > 0)
                {
                    SafeFileHandle? directory = null;
                    try
                    {
                        directory = OpenChild(frame.Handle, entry.Name, directory: true);
                        Metadata current = Verify(directory, entry.Metadata);
                        bool mayRemove = entry.CanRemove && (plan.Location.PreserveTopFolders
                            || current.LastWrite == entry.Metadata.LastWrite);
                        pending.Push(new(entry, directory, path, mayRemove));
                        directory = null;
                    }
                    catch (Exception error) when (IsFileError(error))
                    {
                        frame.ChildRemains = true;
                        issues.Add(path, error);
                    }
                    finally
                    {
                        directory?.Dispose();
                    }
                }
            }
        }
        finally
        {
            while (pending.TryPop(out CleanupFrame? frame))
                frame.Handle.Dispose();
        }
    }

    private static bool Remove(SafeFileHandle parent, Entry entry, string path, Tally removed, Issues issues,
        CleanupDetails? details, CleanupLocation location, ref int sharingRetries, bool repairPermissions = false)
    {
        for (bool mayRetry = true; ; mayRetry = false)
        {
            location.EnsureAvailable?.Invoke();
            try
            {
                using SafeFileHandle handle = OpenForDelete(parent, entry.Name, entry.Metadata, repairPermissions);
                Metadata current = VerifyForRemoval(handle, entry);
                if (location.DirectFileFilter is not null && current.LinkCount != 1)
                    throw new IOException(LocalText.Get("Element ma dowiązanie twarde. Pominięto go."));
                long? freedBytes = details?.EstimatedFreedBytes is not null && !current.IsDirectory && current.LinkCount == 1
                    ? TryReadAllocatedBytes(handle, current.Attributes) : 0;
                Delete(handle);
                removed.Add(entry.Metadata);
                details?.Add(path, current, freedBytes);
                return true;
            }
            catch (Win32Exception error) when (mayRetry && sharingRetries > 0 && IsSharingError(error))
            {
                sharingRetries--;
                Thread.Sleep(SharingRetryDelayMs);
            }
            catch (Exception error) when (IsFileError(error))
            {
                issues.Add(path, error);
                return false;
            }
        }
    }

    private static Metadata VerifyForRemoval(SafeFileHandle handle, Entry entry) =>
        entry.BrokenJunctionTarget is null
            ? Verify(handle, entry.Metadata)
            : VerifyBrokenJunction(handle, entry.Metadata, entry.BrokenJunctionTarget);

    private static Metadata OpenDirectoryInfo(SafeFileHandle handle)
    {
        Metadata metadata = ReadMetadata(handle);
        if (metadata.IsReparsePoint)
            throw new IOException(LocalText.Get("Pominięto dowiązanie lub inny punkt ponownej analizy."));
        if (!metadata.IsDirectory)
            throw new Win32Exception(3);

        return metadata;
    }

    private static Metadata Verify(SafeFileHandle handle, Metadata expected)
    {
        Metadata current = ReadMetadata(handle);
        if (!current.Matches(expected))
            throw new IOException(LocalText.Get("Element zmienił się od ostatniego skanowania. Pominięto go."));
        return current;
    }

    private static bool IsFileError(Exception error) =>
        error is Win32Exception or IOException or UnauthorizedAccessException or InvalidDataException;
    private static bool IsMissing(Win32Exception error) => error.NativeErrorCode is 2 or 3 or 15 or 267;

    private sealed class DirectoryChain : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];
        public Metadata[] Metadata { get; }
        public string? CustomPath { get; }
        public SafeFileHandle Last => handles[^1];

        public DirectoryChain(CleanupLocation location, Metadata[]? expected = null)
        {
            Metadata = new Metadata[location.Components.Length + 1];
            try
            {
                handles.Add(OpenRoot(location.BasePath));
                for (int index = 0; index < Metadata.Length; index++)
                {
                    Metadata current = OpenDirectoryInfo(Last);
                    if (expected is not null && !current.Matches(expected[index]))
                        throw new IOException(LocalText.Get("Lokalizacja zmieniła się od skanowania. Pominięto ją."));
                    Metadata[index] = current;
                    if (index < location.Components.Length)
                        handles.Add(OpenChild(Last, location.Components[index], directory: true, ignoreCase: true));
                }
                if (location.IsCustom)
                {
                    CustomPath = DirectoryPath(Last);
                    CustomFolder.VerifyScope(CustomPath);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            for (int index = handles.Count - 1; index >= 0; index--)
                handles[index].Dispose();
        }
    }

    private sealed class Tally
    {
        private readonly HashSet<FileKey> linkedFiles = [];
        public Counts Counts { get; private set; }

        public void AddDirectory() => Counts += new Counts(0, 1, 0);

        public void Add(Metadata entry)
        {
            if (entry.IsDirectory)
            {
                AddDirectory();
            }
            else
            {
                long bytes = !entry.IsReparsePoint && (entry.LinkCount <= 1 || linkedFiles.Add(entry.Key))
                    ? entry.Length
                    : 0;
                Counts += new Counts(1, 0, bytes);
            }
        }
    }

    private sealed record ScanFrame(
        Entry Entry, SafeFileHandle Handle, string Path, string? Physical, List<(string Name, bool Directory)> Names)
    {
        public int Index { get; set; }
    }

    private sealed record CleanupFrame(Entry Entry, SafeFileHandle Handle, string Path, bool RemoveDirectory)
    {
        public int Index { get; set; }
        public bool ChildRemains { get; set; }
    }
}
