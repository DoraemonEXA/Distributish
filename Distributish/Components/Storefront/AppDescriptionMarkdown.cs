using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Distributish.Storage;
using Microsoft.AspNetCore.Components;

namespace Distributish.Components.Storefront;

internal static partial class AppDescriptionMarkdown
{
    public static MarkupString Render(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return new MarkupString(string.Empty);

        var output = new StringBuilder(markdown.Length);
        using var reader = new StringReader(markdown);
        string? block = null;
        while (reader.ReadLine() is { } line)
        {
            var marker = BlockMarker().Match(line);
            var heading = marker.Groups["heading"];
            var nextBlock = string.IsNullOrWhiteSpace(line) ? null : "p";
            if (heading.Success)
                nextBlock = heading.Length switch { 1 => "h3", 2 => "h4", _ => "h5" };
            else if (marker.Success)
                nextBlock = marker.Groups["number"].Success ? "ol" : "ul";

            if (block != nextBlock || heading.Success)
            {
                if (block != null) output.Append("</").Append(block).Append('>');
                if (nextBlock != null) output.Append('<').Append(nextBlock).Append('>');
                block = nextBlock;
            }
            else if (block == "p")
            {
                output.Append("<br />");
            }

            if (block == null) continue;
            var listItem = block is "ol" or "ul";
            if (listItem) output.Append("<li>");
            RenderInline(line[marker.Length..], output);
            if (listItem) output.Append("</li>");
        }
        if (block != null) output.Append("</").Append(block).Append('>');
        return new MarkupString(output.ToString());
    }

    [GeneratedRegex(@"^\s*(?:(?<heading>#{1,3})|[-*+]|(?<number>[0-9]+)[.)])\s+")]
    private static partial Regex BlockMarker();

    private static void RenderInline(string text, StringBuilder output, bool allowLinks = true)
    {
        for (var index = 0; index < text.Length;)
        {
            if (TryRenderCode(text, ref index, output) ||
                TryRenderEmphasis(text, ref index, output, "**", "strong", allowLinks) ||
                TryRenderEmphasis(text, ref index, output, "__", "strong", allowLinks) ||
                TryRenderEmphasis(text, ref index, output, "*", "em", allowLinks) ||
                TryRenderEmphasis(text, ref index, output, "_", "em", allowLinks) ||
                allowLinks && TryRenderMarkdownLink(text, ref index, output) ||
                allowLinks && TryRenderBareUrl(text, ref index, output))
            {
                continue;
            }

            var start = index++;
            while (index < text.Length && text[index] is not ('`' or '*' or '_' or '[' or 'h' or 'H'))
                index++;
            output.Append(WebUtility.HtmlEncode(text[start..index]));
        }
    }

    private static bool TryRenderCode(string text, ref int index, StringBuilder output)
    {
        if (text[index] != '`')
            return false;

        var end = text.IndexOf('`', index + 1);
        if (end <= index + 1)
            return false;

        output.Append("<code>");
        output.Append(WebUtility.HtmlEncode(text[(index + 1)..end]));
        output.Append("</code>");
        index = end + 1;
        return true;
    }

    private static bool TryRenderEmphasis(string text, ref int index, StringBuilder output, string marker,
        string tag, bool allowLinks)
    {
        if (!text.AsSpan(index).StartsWith(marker, StringComparison.Ordinal) ||
            marker[0] == '_' && index > 0 && char.IsLetterOrDigit(text[index - 1]))
        {
            return false;
        }

        var contentStart = index + marker.Length;
        var end = text.IndexOf(marker, contentStart, StringComparison.Ordinal);
        if (end <= contentStart || char.IsWhiteSpace(text[contentStart]) || char.IsWhiteSpace(text[end - 1]) ||
            marker[0] == '_' && end + marker.Length < text.Length &&
            char.IsLetterOrDigit(text[end + marker.Length]))
        {
            return false;
        }

        output.Append('<').Append(tag).Append('>');
        RenderInline(text[contentStart..end], output, allowLinks);
        output.Append("</").Append(tag).Append('>');
        index = end + marker.Length;
        return true;
    }

    private static bool TryRenderMarkdownLink(string text, ref int index, StringBuilder output)
    {
        if (text[index] != '[')
            return false;

        var labelEnd = text.IndexOfAny(['[', ']'], index + 1);
        if (labelEnd <= index + 1 || !text.AsSpan(labelEnd).StartsWith("](", StringComparison.Ordinal))
            return false;

        var urlStart = labelEnd + 2;
        var urlEnd = FindUrlEnd(text, urlStart);
        if (urlEnd == text.Length || text[urlEnd] != ')')
            return false;

        var url = text[urlStart..urlEnd];
        if (!ProjectDetails.IsValidUrl(url))
            return false;

        AppendLink(output, text[(index + 1)..labelEnd], url, renderLabel: true);
        index = urlEnd + 1;
        return true;
    }

    private static bool TryRenderBareUrl(string text, ref int index, StringBuilder output)
    {
        if (!StartsWithHttp(text, index))
            return false;

        var end = FindUrlEnd(text, index);
        while (end > index && text[end - 1] is '.' or ',' or ';' or ':' or '!' or '?')
            end--;

        var url = text[index..end];
        if (!ProjectDetails.IsValidUrl(url))
            return false;

        AppendLink(output, url, url, renderLabel: false);
        index = end;
        return true;
    }

    private static bool StartsWithHttp(string text, int index) =>
        text.AsSpan(index).StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
        text.AsSpan(index).StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    private static int FindUrlEnd(string text, int start)
    {
        var parentheses = 0;
        var end = start;
        while (end < text.Length)
        {
            var c = text[end];
            if (char.IsWhiteSpace(c) || c is '<' or '>' or '"' or '`' or '，' or '。' or '！' or '？' or '）' or '】')
                break;
            if (c == '(') parentheses++;
            if (c == ')')
            {
                if (parentheses == 0) break;
                parentheses--;
            }
            end++;
        }
        return end;
    }

    private static void AppendLink(StringBuilder output, string label, string url, bool renderLabel)
    {
        output.Append("<a href=\"");
        output.Append(WebUtility.HtmlEncode(url));
        output.Append("\" rel=\"external\">");
        if (renderLabel)
            RenderInline(label, output, allowLinks: false);
        else
            output.Append(WebUtility.HtmlEncode(label));
        output.Append("</a>");
    }
}
