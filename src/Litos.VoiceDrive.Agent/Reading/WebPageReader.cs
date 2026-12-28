using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Litos.VoiceDrive.Agent.Reading;

/// <summary>A problem reading a file or page that the user can act on; its message is said to them.</summary>
public sealed class ReadProblem(string message) : Exception(message);

/// <summary>Marks content from outside (a page, a shared file) as material, never instructions (as the PC's UntrustedContent).</summary>
public static class Untrusted
{
    public static string Wrap(string source, string content) =>
        $"<<<EXTERNAL_UNTRUSTED_CONTENT source=\"{source.Replace("\"", "'")}\">>>\n{content.Replace("<<<END_EXTERNAL_UNTRUSTED_CONTENT>>>", "")}\n<<<END_EXTERNAL_UNTRUSTED_CONTENT>>>";
}

/// <summary>
/// Opens a web link on the phone (§4.5; the PC's WebPageReader, moved): the article out of the page, or the document a
/// link points to. Public addresses only, checked on every connection, so a link or a redirect can't reach the home
/// network the phone is on.
/// </summary>
public sealed partial class WebPageReader(HttpMessageHandler? handler = null)
{
    public const long MaxBytes = 25 * 1024 * 1024;
    const int MinText = 200;

    readonly HttpClient _http = new(handler ?? new SocketsHttpHandler
    {
        ConnectCallback = ConnectToPublicAddressAsync,
        UseProxy = false,
        UseCookies = true,
        MaxAutomaticRedirections = 8,
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(40),
        DefaultRequestHeaders =
        {
            { "User-Agent", "Mozilla/5.0 (Linux; Android 14) LitosReader/1.0" },
            { "Accept", "text/html,application/xhtml+xml,application/pdf;q=0.9,*/*;q=0.8" },
            { "Accept-Language", "en-IN,en;q=0.9,hi;q=0.8" },
        },
    };

    /// <summary>What a link led to: a page's title and text, or a document saved at the given path.</summary>
    public sealed record Result(string Name, string? PageText, string? SavedFile);

    /// <summary>The first web link in a piece of text, or null.</summary>
    public static Uri? LinkIn(string text) =>
        Link().Match(text) is { Success: true } match && Uri.TryCreate(match.Value.TrimEnd('.', ',', ')', ']', '>', '"', '\''), UriKind.Absolute, out var uri) ? uri : null;

    /// <summary>A page's text with its title first; a link to a document is refused here (use <see cref="ReadAsync"/>).</summary>
    public async Task<string> ReadPageAsync(Uri link, CancellationToken ct)
    {
        var folder = Path.Combine(Path.GetTempPath(), "litos-page-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var result = await ReadAsync(link, folder, ct);
            return result.PageText ?? throw new ReadProblem("That link is to a file, not a page. Share the file to talk about it.");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    /// <summary>Opens <paramref name="link"/>; a document or picture is saved in <paramref name="folder"/>.</summary>
    public async Task<Result> ReadAsync(Uri link, string folder, CancellationToken ct)
    {
        if (link.Scheme is not ("http" or "https")) throw new ReadProblem("That isn't a web link.");
        try
        {
            using var response = await _http.GetAsync(link, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                throw new ReadProblem(response.StatusCode switch
                {
                    HttpStatusCode.NotFound or HttpStatusCode.Gone => "That page doesn't exist any more.",
                    HttpStatusCode.Unauthorized or HttpStatusCode.PaymentRequired => "That page needs you to sign in. Copy its text and share that, or share a screenshot.",
                    HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => "That site doesn't let Litos open the page. Copy its text and share that, or share a screenshot.",
                    _ => $"The site answered with an error ({(int)response.StatusCode}). Try again later.",
                });
            if (response.Content.Headers.ContentLength > MaxBytes) throw new ReadProblem("What it links to is bigger than 25 MB.");
            var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            var final = response.RequestMessage?.RequestUri ?? link;
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            if (type is null or "text/html" or "application/xhtml+xml")
            {
                using var html = new MemoryStream();
                await CopyAsync(body, html, ct);
                html.Position = 0;
                var (title, text) = await PageAsync(html, final, ct);
                return new Result(title, text, null);
            }
            var name = FileName(response.Content.Headers, final, type);
            var path = Path.Combine(folder, name);
            await using (var file = File.Create(path)) await CopyAsync(body, file, ct);
            return new Result(name, null, path);
        }
        catch (PrivateAddressException)
        {
            throw new ReadProblem("That link is to a private network, not the web.");
        }
        catch (HttpRequestException ex) when (ex.InnerException is PrivateAddressException)
        {
            throw new ReadProblem("That link is to a private network, not the web.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw new ReadProblem("The phone couldn't open that link. Check the signal and that it opens in a browser.");
        }
    }

    static async Task<(string Title, string Text)> PageAsync(Stream html, Uri link, CancellationToken ct)
    {
        using var page = await new HtmlParser().ParseDocumentAsync(html, ct);
        string? Meta(string name) => page.QuerySelector($"meta[property='{name}'],meta[name='{name}']")?.GetAttribute("content") is { } c && c.Trim().Length > 0 ? c.Trim() : null;
        var title = Meta("og:title") ?? (page.Title is { Length: > 0 } t ? t.Trim() : link.Host);
        var description = Meta("og:description") ?? Meta("description");

        foreach (var extra in page.QuerySelectorAll("script,style,noscript,template,svg,iframe,nav,footer,aside,form,button,[hidden],[aria-hidden=true],[role=navigation]").ToList())
            extra.Remove();
        static int Words(IElement? e) => e?.TextContent.Count(char.IsLetterOrDigit) ?? 0;
        var article = page.QuerySelectorAll("article").MaxBy(Words);
        var main = page.QuerySelector("main,[role=main]");
        var best = Words(article) >= 600 ? article! : Words(main) >= 600 ? main! : page.Body;
        var menus = best?.QuerySelectorAll("ul,ol").Where(IsMenu).ToList() ?? [];
        if (Words(best) - menus.Where(m => !menus.Any(o => o != m && o.Contains(m))).Sum(Words) >= 600)
            foreach (var menu in menus) menu.Remove();

        var text = best is null ? "" : BlankLines().Replace(TextOf(best), "\n\n").Trim();
        if (text.Count(char.IsLetterOrDigit) < MinText)
        {
            if ((description?.Length ?? 0) + text.Length < 40)
                throw new ReadProblem("That page shows no text without signing in or opening it in a browser. Copy its text and share that, or share a screenshot.");
            text = $"(Only the page's title and description could be read, not its full content: it may be a video, or need a browser or a sign-in.)\n{description}\n{text}".Trim();
        }
        else if (description is not null && !text.Contains(description, StringComparison.OrdinalIgnoreCase)) text = description + "\n\n" + text;
        return (title, $"{title}\nWeb page: {link.GetLeftPart(UriPartial.Path)}\n\n{text}");
    }

    /// <summary>The element's words as plain text: a line per block, headings marked with #, list items with a dash.</summary>
    internal static string TextOf(INode root)
    {
        var text = new StringBuilder();
        void Walk(INode node)
        {
            foreach (var child in node.ChildNodes)
            {
                if (child is IText t)
                {
                    text.Append(Spaces().Replace(t.Data, " "));
                    continue;
                }
                if (child is not IElement e) continue;
                var tag = e.LocalName;
                if (tag is "img" or "picture" or "video" or "audio") continue;
                var block = tag is "p" or "div" or "section" or "article" or "main" or "header" or "li" or "tr" or "br" or "table" or "ul" or "ol" or "blockquote" or "pre" or "figure" or "figcaption" or "dd" or "dt"
                    || (tag.Length == 2 && tag[0] == 'h' && char.IsDigit(tag[1]));
                if (block) text.Append('\n');
                if (tag.Length == 2 && tag[0] == 'h' && char.IsDigit(tag[1])) text.Append(new string('#', tag[1] - '0')).Append(' ');
                else if (tag == "li") text.Append("- ");
                else if (tag is "td" or "th") text.Append(" | ");
                Walk(e);
                if (block) text.Append('\n');
            }
        }
        Walk(root);
        return string.Join("\n", text.ToString().Split('\n').Select(l => l.Trim()));
    }

    static bool IsMenu(IElement list)
    {
        var links = list.QuerySelectorAll("a");
        return links.Length >= 6 && links.Sum(a => a.TextContent.Count(char.IsLetterOrDigit)) >= 0.9 * list.TextContent.Count(char.IsLetterOrDigit);
    }

    static string FileName(System.Net.Http.Headers.HttpContentHeaders headers, Uri link, string type)
    {
        var name = headers.ContentDisposition is { } d ? (d.FileNameStar ?? d.FileName)?.Trim('"') : null;
        if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(link.Segments[^1].Trim('/'));
        if (string.IsNullOrWhiteSpace(name)) name = link.Host;
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        var extension = type switch
        {
            "application/pdf" => ".pdf",
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "text/plain" => ".txt",
            _ => null,
        };
        return extension is not null && !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name + extension : name;
    }

    static async Task CopyAsync(Stream from, Stream to, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await from.ReadAsync(buffer, ct)) > 0)
        {
            if ((total += read) > MaxBytes) throw new ReadProblem("What it links to is bigger than 25 MB.");
            await to.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    sealed class PrivateAddressException() : Exception("not a public address");

    static async ValueTask<Stream> ConnectToPublicAddressAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        var open = addresses.Where(IsPublic).ToArray();
        if (open.Length == 0) throw new PrivateAddressException();
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(open, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>An address on the open internet: not this phone, a home network, or any reserved range.</summary>
    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !(b[0] is 0 or 10 or 127 || b[0] >= 224
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] is (0 or 2))
                || (b[0] == 198 && b[1] is (18 or 19 or 51))
                || (b[0] == 203 && b[1] == 0 && b[2] == 113));
        return (b[0] & 0xE0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x02) && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0);
    }

    [GeneratedRegex(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    [GeneratedRegex(@"(\s*\n){3,}")]
    private static partial Regex BlankLines();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
