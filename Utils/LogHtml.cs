using System.Net;
using System.Text.RegularExpressions;

namespace Loggepector.Utils;

internal static class LogHtml
{
    private static readonly Regex Break = new(@"<br\s*/?>|</(?:p|div|li|tr)\s*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Tag = new("""</?[A-Za-z](?:[^>"']|"[^"]*"|'[^']*')*>""", RegexOptions.Compiled);

    internal static string ToText(string html) =>
        WebUtility.HtmlDecode(Tag.Replace(Break.Replace(EmojiMarkup.Replace(html), "\n"), string.Empty));
}
