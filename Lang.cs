using System.Reflection;
using System.Text.Json;

namespace Hostdeck;

/// <summary>
/// UI language. Strings in the code are English; a translation is lang/&lt;code&gt;.json (embedded), a map from
/// the English text to the translated one. Missing entries stay English. The web pages get the same map.
/// </summary>
static class Lang
{
    public static readonly (string Code, string Name)[] Available = [("en", "English"), ("ru", "Русский")];

    static Dictionary<string, string> map = new(StringComparer.Ordinal);

    public static string Code { get; private set; } = "en";
    /// <summary>English text → translation, for the web pages.</summary>
    public static IReadOnlyDictionary<string, string> Table => map;

    public static void Load(string? code)
    {
        Code = Available.Any(l => l.Code == code) ? code! : "en";
        map = new(StringComparer.Ordinal);
        if (Code == "en") return;
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"lang/{Code}.json");
        if (stream == null) return;
        map = JsonSerializer.Deserialize<Dictionary<string, string>>(stream) is { } m ? new(m, StringComparer.Ordinal) : map;
    }

    /// <summary>The translation of <paramref name="en"/>; with arguments it is a format string ({0}, {1}…).</summary>
    public static string T(string en, params object?[] args)
    {
        var s = map.TryGetValue(en, out var t) ? t : en;
        return args.Length == 0 ? s : string.Format(s, args);
    }

    /// <summary>
    /// A count with its word: <paramref name="forms"/> is "{0} host|{0} hosts" in English; a translation may
    /// have more forms (Russian: one|few|many).
    /// </summary>
    public static string P(int n, string forms)
    {
        var all = (map.TryGetValue(forms, out var t) ? t : forms).Split('|');
        int i;
        if (Code == "ru" && all.Length >= 3)
        {
            int m10 = n % 10, m100 = n % 100;
            i = m10 == 1 && m100 != 11 ? 0 : m10 is >= 2 and <= 4 && (m100 < 10 || m100 >= 20) ? 1 : 2;
        }
        else i = n == 1 ? 0 : all.Length - 1;
        return string.Format(all[Math.Min(i, all.Length - 1)], n);
    }
}
