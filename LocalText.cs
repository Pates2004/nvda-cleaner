using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace TrashCleaner;

internal static partial class LocalText
{
    private static readonly Dictionary<string, string>? English = LoadEnglish();
    public static bool IsEnglish => English is not null;
    public static CultureInfo Culture { get; } = CultureInfo.GetCultureInfo(IsEnglish ? "en-US" : "pl-PL");

    public static string Get(string message) => English?.GetValueOrDefault(message) ?? message;

    public static string Format(FormattableString message) =>
        string.Format(Culture, Get(message.Format), message.GetArguments());

    public static string Error(Exception error)
    {
        if (error is not Win32Exception win32)
            return error.Message;
        if (WindowsFiles.IsSharingError(win32))
            return Get("Element jest używany. Zamknij aplikację, która go otworzyła, i ponów czyszczenie.");
        if (!IsEnglish)
            return error.Message;

        const uint fromSystemIgnoreInserts = 0x1200;
        const uint englishLanguage = 0x0409;
        char[] buffer = new char[2048];
        uint written = FormatMessageW(fromSystemIgnoreInserts, 0, (uint)win32.NativeErrorCode, englishLanguage,
            buffer, (uint)buffer.Length, 0);
        return written == 0 ? $"Windows error {win32.NativeErrorCode}." : new string(buffer, 0, (int)written).Trim();
    }

    private static Dictionary<string, string>? LoadEnglish()
    {
        if (Environment.GetEnvironmentVariable("TRASH_CLEANER_LANGUAGE") != "en")
            return null;
        using Stream? source = typeof(LocalText).Assembly.GetManifestResourceStream("TrashCleaner.English");
        return source is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(source);
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint FormatMessageW(uint flags, nint source, uint message, uint language,
        [Out] char[] buffer, uint size, nint arguments);
}
