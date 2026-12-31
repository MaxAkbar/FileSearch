using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace FileSearch.Core.Extractors;

internal static class MarkupText
{
    // These run over untrusted document content; time-box them like
    // RegexQuery does so a pathological input can't stall a worker.
    private static readonly TimeSpan s_regexTimeout = TimeSpan.FromSeconds(2);

    private static readonly Regex s_blockTagRegex = new(@"<\s*(br|p|div|li|tr|td|th|h[1-6]|section|article|header|footer)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, s_regexTimeout);
    private static readonly Regex s_tagRegex = new("<[^>]+>", RegexOptions.CultureInvariant, s_regexTimeout);
    private static readonly Regex s_scriptAndStyleRegex = new(@"<\s*(script|style)\b[^>]*>.*?<\s*/\s*\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, s_regexTimeout);
    private static readonly Regex s_commentRegex = new(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant, s_regexTimeout);

    public static string FromXml(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        var withBreaks = s_blockTagRegex.Replace(value, " ");
        var withoutTags = s_tagRegex.Replace(withBreaks, " ");
        return Normalize(WebUtility.HtmlDecode(withoutTags));
    }

    public static string FromHtml(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        return FromXml(WithoutScriptsAndComments(value));
    }

    internal static string WithoutScriptsAndComments(string value, bool preserveLines = false)
    {
        if (!preserveLines)
            return s_commentRegex.Replace(s_scriptAndStyleRegex.Replace(value, " "), " ");

        // HTML source anchors count newlines even inside removed content.
        static string Blank(Match match)
        {
            int breaks = match.ValueSpan.Count('\n');
            return breaks == 0 ? " " : new string('\n', breaks);
        }

        return s_commentRegex.Replace(s_scriptAndStyleRegex.Replace(value, Blank), Blank);
    }

    public static string Normalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        var sb = new StringBuilder(value.Length);
        bool inWhitespace = false;

        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inWhitespace)
                {
                    sb.Append(' ');
                    inWhitespace = true;
                }
            }
            else
            {
                sb.Append(ch);
                inWhitespace = false;
            }
        }

        return sb.ToString().Trim();
    }

}
