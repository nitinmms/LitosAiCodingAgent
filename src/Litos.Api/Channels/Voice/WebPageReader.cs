using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Litos.Tools.Attachments;

namespace Litos.Api.Channels.Voice;

/// <summary>What a link led to: a page's title and text, or, when the link was to a document or picture, a file of that name (left at the given path).</summary>
public sealed record WebContent(string Name, string? PageText);

/// <summary>
/// Opens a web link the user shared from the phone (docs/ReadMe_VoiceDrive.md §13.9) and gets the article out of the page.
/// No browser and no sign-in: it sees what the site gives anyone. Only public addresses: a link must not be a way to
/// reach the home network or the other containers, and as the check is made on every connection, neither can a redirect.
/// </summary>
public sealed partial class WebPageReader(IAttachmentConverter converter, HttpMessageHandler? handler = null)
{
    private const long MaxBytes = 25 * 1024 * 1024;

    /// <summary>Less text than this in a page means the site showed no article: a sign-in or an app-only page.</summary>
    private const int MinText = 200;

    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler
    {
        ConnectCallback = ConnectToPublicAddressAsync,
        UseProxy = false, // a proxy would connect for us, unchecked
        UseCookies = true, // some sites redirect in circles without
        MaxAutomaticRedirections = 8,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(40),
        DefaultRequestHeaders =
        {
            { "User-Agent", "Mozilla/5.0 (compatible; LitosReader/1.0)" },
            { "Accept", "text/html,application/xhtml+xml,application/pdf;q=0.9,*/*;q=0.8" },
            { "Accept-Language", "en-IN,en;q=0.9,hi;q=0.8" },
        },
    };

    /// <summary>The first web link in a piece of text, or null.</summary>
    public static Uri? LinkIn(string text) =>
        Link().Match(text) is { Success: true } match && Uri.TryCreate(match.Value.TrimEnd('.', ',', ')', ']', '>', '"', '\''), UriKind.Absolute, out var uri) ? uri : null;

    /// <summary>Opens <paramref name="link"/>. Problems the user can act on are thrown as <see cref="SharedFileException"/>.</summary>
    /// <param name="downloadTo">Where a linked document or picture is put; nothing is written for a page.</param>
    public async Task<WebContent> ReadAsync(Uri link, string downloadTo, CancellationToken ct)
    {
        if (link.Scheme is not ("http" or "https")) throw new SharedFileException("That isn't a web link.");
        try
        {
            using var response = await _http.GetAsync(link, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                throw new SharedFileException(response.StatusCode switch
                {
                    HttpStatusCode.NotFound or HttpStatusCode.Gone => "That page doesn't exist any more.",
                    HttpStatusCode.Unauthorized or HttpStatusCode.PaymentRequired => "That page needs you to sign in. Copy its text and share that, or share a screenshot.",
                    HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => "That site doesn't let Litos open the page. Copy its text and share that, or share a screenshot.",
                    _ => $"The site answered with an error ({(int)response.StatusCode}). Try again later.",
                });
            if (response.Content.Headers.ContentLength > MaxBytes) throw new SharedFileException("What it links to is bigger than 25 MB.");
            var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            var final = response.RequestMessage?.RequestUri ?? link;
            await using var body = await response.Content.ReadAsStreamAsync(ct);

            if (type is null or "text/html" or "application/xhtml+xml")
            {
                using var html = new MemoryStream();
                await CopyAsync(body, html, ct);
                html.Position = 0;
                return await PageAsync(html, final, ct);
            }
            await using (var file = File.Create(downloadTo)) await CopyAsync(body, file, ct);
            return new WebContent(FileName(response.Content.Headers, final, type), null);
        }
        catch (PrivateAddressException)
        {
            throw new SharedFileException("That link is to a private network, not the web.");
        }
        catch (HttpRequestException ex) when (ex.InnerException is PrivateAddressException)
        {
            throw new SharedFileException("That link is to a private network, not the web.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw new SharedFileException("Your PC couldn't open that link. Check it opens in a browser, then try again.");
        }
    }

    private async Task<WebContent> PageAsync(Stream html, Uri link, CancellationToken ct)
    {
        var parser = new HtmlParser();
        using var page = await parser.ParseDocumentAsync(html, ct);
        string? Meta(string name) => page.QuerySelector($"meta[property='{name}'],meta[name='{name}']")?.GetAttribute("content") is { } c && c.Trim().Length > 0 ? c.Trim() : null;
        var title = Meta("og:title") ?? (page.Title is { Length: > 0 } t ? t.Trim() : link.Host);
        var description = Meta("og:description") ?? Meta("description");

        foreach (var extra in page.QuerySelectorAll("script,style,noscript,template,svg,iframe,nav,footer,aside,form,button,[hidden],[aria-hidden=true],[role=navigation]").ToList())
            extra.Remove();
        static int Words(IElement? e) => e?.TextContent.Count(char.IsLetterOrDigit) ?? 0;
        var article = page.QuerySelectorAll("article").MaxBy(Words);
        var main = page.QuerySelector("main,[role=main]");
        var best = Words(article) >= 600 ? article! : Words(main) >= 600 ? main! : page.Body;
        // Words only: link addresses and pictures mean nothing spoken aloud.
        foreach (var picture in best?.QuerySelectorAll("img,picture,video").ToList() ?? []) picture.Remove();
        // Menus and language lists: long lists of nothing but links, unless that is all there is (a front page).
        var menus = best?.QuerySelectorAll("ul,ol").Where(IsMenu).ToList() ?? [];
        if (Words(best) - menus.Where(m => !menus.Any(o => o != m && o.Contains(m))).Sum(Words) >= 600)
            foreach (var menu in menus) menu.Remove();
        foreach (var anchor in best?.QuerySelectorAll("a").ToList() ?? []) anchor.OuterHtml = anchor.InnerHtml;

        var text = "";
        if (Words(best) > 0)
            text = (await converter.ConvertAsync(new StreamSource(
                new MemoryStream(Encoding.UTF8.GetBytes($"<html><head><meta charset=\"utf-8\"></head><body>{best!.InnerHtml}</body></html>")), ".html", "text/html"), ct)).Markdown.Trim();
        text = BlankLines().Replace(text, "\n\n");

        if (text.Count(char.IsLetterOrDigit) < MinText)
        {
            if ((description?.Length ?? 0) + text.Length < 40)
                throw new SharedFileException("That page shows no text without signing in or opening it in a browser. Copy its text and share that, or share a screenshot.");
            text = $"(Only the page's title and description could be read, not its full content: it may be a video, or need a browser or a sign-in.)\n{description}\n{text}".Trim();
        }
        else if (description is not null && !text.Contains(description, StringComparison.OrdinalIgnoreCase)) text = description + "\n\n" + text;
        return new WebContent(title, $"{title}\nWeb page: {link.GetLeftPart(UriPartial.Path)}\n\n{text}");
    }

    private static bool IsMenu(IElement list)
    {
        var links = list.QuerySelectorAll("a");
        return links.Length >= 6 && links.Sum(a => a.TextContent.Count(char.IsLetterOrDigit)) >= 0.9 * list.TextContent.Count(char.IsLetterOrDigit);
    }

    private static string FileName(HttpContentHeaders headers, Uri link, string type)
    {
        var name = headers.ContentDisposition is { } d ? (d.FileNameStar ?? d.FileName)?.Trim('"') : null;
        if (string.IsNullOrWhiteSpace(name)) name = Uri.UnescapeDataString(link.Segments[^1].Trim('/'));
        if (string.IsNullOrWhiteSpace(name)) name = link.Host;
        // The type decides how it is read, whatever the address ends in.
        var extension = type switch
        {
            "application/pdf" => ".pdf",
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            "text/plain" => ".txt",
            _ => null,
        };
        return extension is not null && !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name + extension : name;
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await from.ReadAsync(buffer, ct)) > 0)
        {
            if ((total += read) > MaxBytes) throw new SharedFileException("What it links to is bigger than 25 MB.");
            await to.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    // ---------- only the public web ----------

    private sealed class PrivateAddressException() : Exception("not a public address");

    private static async ValueTask<Stream> ConnectToPublicAddressAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        var open = addresses.Where(IsPublic).ToArray();
        if (open.Length == 0) throw new PrivateAddressException();
        // Connects to the addresses just checked, so the name can't resolve to something else in between.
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

    /// <summary>An address on the open internet: not this machine, a home or container network, or any reserved range.</summary>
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
        // Global unicast only, without the ranges that carry an IPv4 address inside (6to4, Teredo).
        return (b[0] & 0xE0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x02) && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0);
    }

    [GeneratedRegex(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase)]
    private static partial Regex Link();

    [GeneratedRegex(@"(\s*\n){3,}")]
    private static partial Regex BlankLines();
}
