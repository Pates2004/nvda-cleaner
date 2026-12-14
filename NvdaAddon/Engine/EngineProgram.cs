using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Globalization;
using System.ComponentModel;
using System.Net.Http;

namespace TrashCleaner;

internal static class EngineProgram
{
    private static readonly JsonSerializerOptions Protocol = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly JsonSerializerOptions RequestOptions = new(JsonSerializerDefaults.Web);
    private sealed record CleanupRequest(string[] Targets, int MinimumAgeDays, CustomFolder[]? CustomFolders,
        string[]? Exclusions, string[]? HiddenTargets, CleanupReporting? Reporting, bool RemoveBrokenJunctions = true,
        bool RepairPermissions = false);

    private static int Main(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        return Run(args, Console.In, Console.Out, Console.Error, CleanupReport.DocumentsPath);
    }

    internal static int Run(string[] args, TextReader input, TextWriter output, TextWriter errors, Func<string> reportDirectory)
    {
        CleanupSelection selected;
        try
        {
            if (args is ["--check-addon-update"])
            {
                ReleasePackage? package = ReleaseUpdate.CheckAsync(addon: true).GetAwaiter().GetResult();
                Send(output, new { Current = ReleaseUpdate.CurrentVersion, Package = package });
                return 0;
            }
            if (args is ["--download-addon-update"])
            {
                string[] query = ReadJson<string[]>(input);
                if (query is not [string version, string digest])
                    throw new InvalidDataException(LocalText.Get("Brak danych wydania dodatku."));
                Send(output, ReleaseUpdate.DownloadAddonAsync(version, digest).GetAwaiter().GetResult());
                return 0;
            }
            if (args is ["--archive-addon-update"])
            {
                string[] query = ReadJson<string[]>(input);
                if (query is not [string version, string token] || !Guid.TryParseExact(token, "N", out Guid id))
                    throw new InvalidDataException(LocalText.Get("Brak danych pobranej paczki."));
                ReleaseUpdate.ArchiveAddon(version, id);
                Send(output, new { Archived = true });
                return 0;
            }
            if (args is ["--log-path"])
            {
                Send(output, new { Path = CleanupIssueLog.FilePath(reportDirectory()) });
                return 0;
            }
            if (args is ["--catalog"])
            {
                Send(output, CleanupTargets.FactoryOptions());
                return 0;
            }
            if (args is ["--validate-exclusion"])
            {
                Send(output, new { Path = CleanupExclusions.Normalize(ReadJson<string>(input)) });
                return 0;
            }
            if (args is ["--validate-folder"])
            {
                string path = Cleaner.ValidateCustomFolder(ReadJson<CustomFolder>(input));
                Send(output, new { Path = path });
                return 0;
            }
            selected = args switch
            {
                [] => new(CleanupTargets.Defaults(), CleanupTargets.DefaultAgeDays),
                ["--request"] => ReadRequest(input),
                ["--targets", string ids] => new(ParseTargets(ids), CleanupTargets.DefaultAgeDays),
                ["--targets", string ids, "--min-age", string age]
                    when int.TryParse(age, NumberStyles.None, CultureInfo.InvariantCulture, out int days)
                    => new(ParseTargets(ids), CleanupTargets.ValidateAge(days)),
                _ => throw new InvalidDataException(LocalText.Get("Nieprawidłowy parametr miejsc czyszczenia."))
            };
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException
            or Win32Exception or JsonException or ArgumentException or HttpRequestException or OperationCanceledException
            or KeyNotFoundException or InvalidOperationException)
        {
            errors.WriteLine(LocalText.Error(error));
            return 2;
        }

        try
        {
            ScanResult scan = Cleaner.ScanLocations(CleanupTargets.Resolve(selected), selected.RepairPermissions);
            return RunCleanup(scan, input, output, selected.Reporting, reportDirectory);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException)
        {
            errors.WriteLine(LocalText.Error(error));
            return 2;
        }
    }

    internal static CleanupSelection ReadRequest(TextReader input)
    {
        CleanupRequest payload = ReadJson<CleanupRequest>(input);
        CustomFolder[] folders = CleanupTargets.ReadCustomFolders(payload.CustomFolders);
        return new(CleanupTargets.Parse(payload.Targets ?? throw new InvalidDataException(LocalText.Get("Brak listy miejsc czyszczenia.")), folders),
            CleanupTargets.ValidateAge(payload.MinimumAgeDays))
        {
            CustomFolders = folders,
            Exclusions = CleanupExclusions.Read((payload.Exclusions ?? []).Select(path => new ExcludedPath(path))),
            HiddenTargets = CleanupTargets.Parse(payload.HiddenTargets ?? []),
            Reporting = payload.Reporting ?? new(),
            RemoveBrokenJunctions = payload.RemoveBrokenJunctions,
            RepairPermissions = payload.RepairPermissions
        };
    }

    private static T ReadJson<T>(TextReader input) where T : class =>
        JsonSerializer.Deserialize<T>(input.ReadLine() ?? "", RequestOptions)
        ?? throw new InvalidDataException(LocalText.Get("Brak danych czyszczenia."));

    private static HashSet<string> ParseTargets(string ids) =>
        CleanupTargets.Parse(ids.Split(',', StringSplitOptions.RemoveEmptyEntries));

    internal static int RunSelected(ScanResult scan, TextReader input, TextWriter output, Func<string> reportDirectory) =>
        RunCleanup(scan, input, output, new(), reportDirectory);

    private static int RunCleanup(ScanResult scan, TextReader input, TextWriter output, CleanupReporting options,
        Func<string> reportDirectory)
    {
        bool canClean = ReportText.Removable(scan).HasEntries;
        Send(output, new
        {
            Phase = "preview",
            Summary = canClean ? ReportText.Confirmation(scan, options.IncludePreservedFolders)
                : ReportText.Summary(scan, includePreservedFolders: options.IncludePreservedFolders),
            Text = ReportText.Create(scan, cleanup: null, includePreservedFolders: options.IncludePreservedFolders),
            CanClean = canClean,
            scan.CanRepairPermissions,
            Issues = scan.Issues.Count,
            Locations = ReportText.InteractiveLocations(scan)
        });

        string? cleanupCommand = input.ReadLine();
        if (cleanupCommand is "clean-selected" or "clean-selected-repair")
        {
            ScanResult selection = scan.SelectLocations(ReadJson<int[]>(input));
            if (selection.Drives.Count == 0)
                return 0;
            scan = selection;
        }
        else if (cleanupCommand is not ("clean" or "clean-repair"))
        {
            return 0;
        }

        bool reportAvailable = canClean && options.IsEnabled;
        CleanupResult cleanup;
        try
        {
            bool repairPermissions = cleanupCommand is "clean-repair" or "clean-selected-repair";
            cleanup = reportAvailable ? Cleaner.CleanWithDetails(scan, repairPermissions) : Cleaner.Clean(scan, repairPermissions);
        }
        catch (Exception error)
        {
            Issues issues = new();
            issues.Add(LocalText.Get("Czyszczenie przerwane"), error);
            cleanup = new([], issues);
        }
        DateTimeOffset completedAt = DateTimeOffset.Now;
        CleanupReport? report = reportAvailable ? new(cleanup, scan.Issues, reportDirectory(), completedAt) : null;
        if (options.AutoSave && report is not null)
            report.SaveAsync().GetAwaiter().GetResult();

        string notes = ReportText.Notes(scan.Issues, cleanup.Issues);
        CleanupIssueLog issueLog = new(notes, reportDirectory, LocalText.Get("Dodatek NVDA"), completedAt);
        if (options.LogErrors)
            issueLog.Save();

        bool canSaveLog = options.AskToSaveLog && issueLog.CanSave;
        bool canSaveReport = report is not null && report.SavedPath is null && (options.ShowSummary || options.AskToSave);
        Send(output, new
        {
            Phase = "result",
            Summary = ReportText.CleanupAnnouncement(cleanup, scan.Issues),
            Text = ReportText.Cleanup(cleanup, scan.Issues).TrimEnd(),
            Speech = ReportText.Cleanup(cleanup, scan.Issues, includeIssueDetails: false).TrimEnd(),
            Issues = cleanup.Issues.Count + scan.Issues.Count,
            Notes = notes,
            NotesStatus = issueLog.Status,
            CanSaveLog = canSaveLog,
            ReportAvailable = reportAvailable,
            CanSaveReport = canSaveReport,
            ReportStatus = report?.Status,
            ReportPath = report?.SavedPath
        });
        if (!(canSaveReport || canSaveLog))
            return 0;

        string? command = input.ReadLine();
        bool saveReport = canSaveReport && command is ("save" or "save-both");
        bool saveLog = canSaveLog && command is ("save-log" or "save-both");
        if (saveReport && report is not null)
            report.SaveAsync().GetAwaiter().GetResult();
        if (saveLog)
            issueLog.Save();
        if (saveReport || saveLog)
        {
            Send(output, new
            {
                Phase = "report",
                ReportStatus = report?.Status,
                ReportPath = report?.SavedPath,
                NotesStatus = issueLog.Status
            });
        }
        return 0;
    }

    private static void Send<T>(TextWriter output, T message)
    {
        output.WriteLine(JsonSerializer.Serialize(message, Protocol));
        output.Flush();
    }
}
