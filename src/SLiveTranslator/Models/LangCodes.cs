using System;
using System.Globalization;

namespace SLiveTranslator.Models;

public static class LangCodes
{
    /// <summary>Maps a Windows OCR language tag (e.g. "en-US", "zh-Hans-CN") to a translator source code.</summary>
    public static string FromOcrTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return "auto";
        if (tag.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            bool traditional = tag.Contains("Hant", StringComparison.OrdinalIgnoreCase)
                               || tag.EndsWith("TW", StringComparison.OrdinalIgnoreCase)
                               || tag.EndsWith("HK", StringComparison.OrdinalIgnoreCase);
            return traditional ? "zh-TW" : "zh-CN";
        }
        return tag.Split('-')[0].ToLowerInvariant();
    }

    /// <summary>The text is in the target language already: no service translates it (MyMemory answers with an error).</summary>
    public static bool Same(string src, string tgt) => src.Trim().Equals(tgt.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>"Tiếng Việt (vi)": the language's own name; the code alone when Windows does not know it.</summary>
    public static string Label(string code)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(code, predefinedOnly: true);
            string name = culture.NativeName;
            return $"{(name.Length > 0 ? char.ToUpper(name[0], culture) + name[1..] : name)} ({code})";
        }
        catch (CultureNotFoundException)
        {
            return code;
        }
    }

    public static readonly string[] CommonTargets =
    [
        "en", "vi", "ja", "ko", "zh-CN", "zh-TW", "th", "id", "ms", "fr", "de", "es", "pt", "it", "ru", "ar", "hi", "tr", "pl", "nl", "uk",
    ];
}
