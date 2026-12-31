using System.Collections.Generic;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FileSearch.Core.Extractors;

/// <summary>
/// Extracts visible HTML text as numbered lines separated by block elements and explicit breaks.
/// </summary>
public sealed class HtmlExtractor : ITextExtractor
{
    // Consume a whole tag, including quoted attributes which may contain '>' or newlines.
    private static readonly Regex s_tagOrNewline = new(
        """\n|<(?<end>/)?(?<name>[a-z!][\w:.-]*)(?=[\s/>])(?:[^<>"']|"[^"]*"|'[^']*')*>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly HashSet<string> s_blockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "body", "br", "caption", "dd", "details",
        "div", "dl", "dt", "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2",
        "h3", "h4", "h5", "h6", "header", "hr", "li", "main", "nav", "ol", "option", "p",
        "pre", "section", "summary", "table", "td", "textarea", "th", "title", "tr", "ul",
    };

    public string ExtractorId => "filesearch.html";

    public string ExtractorVersion => "2";

    public IReadOnlyCollection<string> SupportedExtensions { get; } = new[] { ".html", ".htm" };

    public async IAsyncEnumerable<TextLine> ExtractAsync(
        string path,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var content = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        var html = MarkupText.WithoutScriptsAndComments(content.ReplaceLineEndings("\n"), preserveLines: true);
        var text = new StringBuilder();
        int start = 0, number = 0, sourceLine = 1, firstTextLine = 1;
        bool preformatted = false;
        for (var token = s_tagOrNewline.Match(html); ; token = token.NextMatch())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = token.Success ? token.Index : html.Length;
            var raw = html.AsSpan(start, end - start);
            if (text.Length > 0 || !raw.IsWhiteSpace())
            {
                if (text.Length == 0)
                    firstTextLine = sourceLine;
                text.Append(raw);
            }

            // Source wraps within inline content are spaces. Only a rendered break
            // ends a search row, so wrapped phrases still match on one line.
            var tag = token.Groups["name"].Value;
            bool newline = token.Success && html[token.Index] == '\n';
            bool endsRow = !token.Success || s_blockTags.Contains(tag) || (newline && preformatted);
            if (text.Length > 0 && endsRow)
            {
                var line = MarkupText.Normalize(WebUtility.HtmlDecode(text.ToString()));
                text.Clear();
                if (line.Length > 0)
                {
                    // Preview rows are contiguous. The editor needs the original HTML line.
                    var anchor = new SourceAnchor(SourceAnchorKind.Text, string.Empty, Line: firstTextLine);
                    yield return new TextLine(++number, line, anchor);
                }
            }
            else if (text.Length > 0)
            {
                text.Append(' ');
            }

            if (!token.Success)
                break;
            if (tag.Equals("pre", StringComparison.OrdinalIgnoreCase) || tag.Equals("textarea", StringComparison.OrdinalIgnoreCase))
                preformatted = !token.Groups["end"].Success;
            sourceLine += token.ValueSpan.Count('\n');
            start = token.Index + token.Length;
        }
    }
}
