using System.Text;
using System.Text.RegularExpressions;
using Markdig;

namespace Orboard.Modules.HomeCloud.Services;

/// <summary>Rendert Markdown ohne Roh-HTML und ohne skriptfähige URL-Schemata.</summary>
public sealed class MarkdownService
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .Build();

    private static readonly Regex UrlAttribute = new(
        @"(?<prefix>\b(?:href|src)\s*=\s*[\""'])(?<url>.*?)(?<suffix>[\""'])",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex TaskCheckbox = new(
        @"<input\b(?<attributes>[^>]*)>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex CheckboxType = new(
        @"\btype\s*=\s*[\""']checkbox[\""']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex TypeAttribute = new(
        @"\s+type\s*=\s*(?:\""[^\""]*\""|'[^']*'|[^\s>]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex DisabledAttribute = new(
        @"\s+disabled(?:\s*=\s*(?:\""[^\""]*\""|'[^']*'|[^\s>]+))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex CodeSegment = new(
        @"<(pre|code)\b[^>]*>.*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex Mark = new(
        @"(?<![=])==(?<text>[^=\r\n]+?)==(?![=])",
        RegexOptions.CultureInvariant);

    public string ToHtml(string? markdown, bool makeTasksInteractive = true)
    {
        var html = Markdown.ToHtml(markdown ?? string.Empty, Pipeline);
        if (makeTasksInteractive)
        {
            html = MakeTasksInteractive(html);
        }
        html = ReplaceMarks(html);
        return UrlAttribute.Replace(html, match =>
        {
            var url = match.Groups["url"].Value;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps &&
                uri.Scheme != Uri.UriSchemeMailto)
            {
                return match.Groups["prefix"].Value + "#" + match.Groups["suffix"].Value;
            }
            return match.Value;
        });
    }

    private static string MakeTasksInteractive(string html)
    {
        var index = 0;
        return TaskCheckbox.Replace(html, match =>
        {
            var original = match.Groups["attributes"].Value;
            if (!CheckboxType.IsMatch(original))
            {
                return match.Value;
            }

            var attributes = TypeAttribute.Replace(original, "");
            attributes = DisabledAttribute.Replace(attributes, "")
                .Replace("/", "")
                .Trim();
            var suffix = attributes.Length == 0 ? "" : " " + attributes;
            return $"<input type=\"checkbox\" data-task=\"{index++}\" aria-label=\"erledigt\"{suffix}>";
        });
    }

    private static string ReplaceMarks(string html)
    {
        var output = new StringBuilder();
        var position = 0;
        foreach (Match code in CodeSegment.Matches(html))
        {
            output.Append(ReplaceMarkText(html[position..code.Index]));
            output.Append(code.Value);
            position = code.Index + code.Length;
        }

        output.Append(ReplaceMarkText(html[position..]));
        return output.ToString();
    }

    private static string ReplaceMarkText(string text)
    {
        var output = new StringBuilder();
        var position = 0;
        while (position < text.Length)
        {
            var tagStart = text.IndexOf('<', position);
            if (tagStart < 0)
            {
                output.Append(Mark.Replace(text[position..], match => $"<mark>{match.Groups["text"].Value}</mark>"));
                break;
            }

            output.Append(Mark.Replace(text[position..tagStart], match => $"<mark>{match.Groups["text"].Value}</mark>"));
            var tagEnd = text.IndexOf('>', tagStart);
            if (tagEnd < 0)
            {
                output.Append(text[tagStart..]);
                break;
            }

            output.Append(text[tagStart..(tagEnd + 1)]);
            position = tagEnd + 1;
        }

        return output.ToString();
    }
}
