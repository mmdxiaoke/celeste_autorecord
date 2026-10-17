using System.Reflection;
using Celeste;

namespace CelesteAutoRecord.Mod;

internal static class RecorderText
{
    // Braces are dialogue commands in Celeste and are removed by Dialog.Clean.
    // Use a literal token; never interpret translated text as a .NET format string.
    private const string ValueToken = "%VALUE%";
    private static readonly Dictionary<string, string> fallback = LoadFallback();

    public static string Get(string key)
    {
        if (Dialog.Language != null && Dialog.Has(key)) return Dialog.Clean(key);
        return fallback.GetValueOrDefault(key, "AutoRecord");
    }

    public static string Format(string key, string value) => Get(key).Replace(ValueToken, value, StringComparison.Ordinal);

    private static Dictionary<string, string> LoadFallback()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("CelesteAutoRecord.Dialog.English.txt")!;
        using var reader = new StreamReader(stream);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line) {
            var separator = line.IndexOf('=');
            if (separator <= 0) continue;
            result[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }
        return result;
    }
}
