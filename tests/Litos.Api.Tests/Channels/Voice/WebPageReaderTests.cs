using System.Net;
using System.Text;
using Litos.Api.Channels.Voice;
using Litos.Tools.Attachments;

namespace Litos.Api.Tests.Channels.VoiceDrive;

/// <summary>Web links shared from the phone (docs/ReadMe_VoiceDrive.md §13.9): what the PC gets out of one.</summary>
public sealed class WebPageReaderTests : IDisposable
{
    private readonly string _download = Path.Combine(Path.GetTempPath(), "litos-web-" + Guid.NewGuid().ToString("N"));
    private static readonly string Story = string.Join(" ", Enumerable.Repeat("The new bridge over the Ganga opened on Monday after four years of work.", 15));

    public void Dispose() => File.Delete(_download);

    /// <summary>Gives back the HTML it was handed, so a test sees what was kept of the page.</summary>
    private sealed class Echo : IAttachmentConverter
    {
        public async Task<DocumentMarkdown> ConvertAsync(AttachmentSource source, CancellationToken ct) =>
            new("t", await new StreamReader(((StreamSource)source).Stream).ReadToEndAsync(ct), []);
    }

    private sealed class Site(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = answer();
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private Task<WebContent> ReadAsync(string body, string type = "text/html", HttpStatusCode status = HttpStatusCode.OK, string link = "https://example.com/story?id=secret") =>
        new WebPageReader(new Echo(), new Site(() => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, type) }))
            .ReadAsync(new Uri(link), _download, CancellationToken.None);

    [Fact]
    public async Task APage_GivesItsTitleAndArticle_WithoutTheRest()
    {
        var page = await ReadAsync($"""
            <html><head><title>Site</title><meta property="og:title" content="Bridge opens"><script>track()</script></head>
            <body><nav>Home Sports Weather</nav><article><h1>Bridge opens</h1><p>{Story} <a href="https://tracker.example/x">More</a></p></article>
            <div>Read next: celebrity gossip</div><footer>Copyright</footer></body></html>
            """);
        Assert.Equal("Bridge opens", page.Name);
        Assert.Contains("opened on Monday", page.PageText);
        Assert.Contains("Web page: https://example.com/story", page.PageText);
        foreach (var rest in new[] { "track()", "Sports", "gossip", "Copyright", "tracker.example", "secret" })
            Assert.DoesNotContain(rest, page.PageText);
        Assert.False(File.Exists(_download));
    }

    [Fact]
    public async Task LongListsOfLinks_AreLeftOut_UnlessTheyAreThePage()
    {
        var menu = "<ul>" + string.Concat(Enumerable.Range(1, 8).Select(i => $"<li><a href='/l{i}'>Language {i}</a></li>")) + "</ul>";
        var story = (await ReadAsync($"<html><body><main>{menu}<p>{Story}</p></main></body></html>")).PageText;
        Assert.Contains("opened on Monday", story);
        Assert.DoesNotContain("Language 3", story);

        var headlines = "<ul>" + string.Concat(Enumerable.Range(1, 8).Select(i => $"<li><a href='/s{i}'>Headline number {i} about something that happened today in the city</a></li>")) + "</ul>";
        var front = (await ReadAsync($"<html><body>{headlines}</body></html>")).PageText;
        Assert.Contains("Headline number 3", front);
        Assert.DoesNotContain("<a", front);
    }

    [Fact]
    public async Task APageWithOnlyADescription_SaysThatIsAllThereIs()
    {
        var page = await ReadAsync("""<html><head><meta property="og:title" content="A video"><meta property="og:description" content="How to grow tomatoes on a balcony, in ten minutes."></head><body><div id="app"></div></body></html>""");
        Assert.Contains("Only the page's title and description", page.PageText);
        Assert.Contains("tomatoes", page.PageText);
    }

    [Fact]
    public async Task APageWithNothingToRead_SaysWhatToDoInstead()
    {
        var problem = await Assert.ThrowsAsync<SharedFileException>(() => ReadAsync("<html><body><div id='root'></div></body></html>"));
        Assert.Contains("screenshot", problem.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "doesn't exist")]
    [InlineData(HttpStatusCode.Forbidden, "doesn't let Litos")]
    [InlineData(HttpStatusCode.BadGateway, "502")]
    public async Task AnErrorPage_IsNotReadAsIfItWereTheStory(HttpStatusCode status, string says) =>
        Assert.Contains(says, (await Assert.ThrowsAsync<SharedFileException>(() => ReadAsync(Story, status: status))).Message);

    [Fact]
    public async Task ALinkToADocument_IsKeptAsThatFile()
    {
        var found = await ReadAsync("%PDF-1.7", "application/pdf", link: "https://example.com/reports/annual%20report");
        Assert.Null(found.PageText);
        Assert.Equal("annual report.pdf", found.Name);
        Assert.Equal("%PDF-1.7", File.ReadAllText(_download));
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080/")]
    [InlineData("http://localhost/")]
    [InlineData("http://192.168.1.1/admin")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://[::1]/")]
    public async Task LinksIntoTheHomeNetwork_AreRefused(string link)
    {
        var reader = new WebPageReader(new Echo()); // the real connection code
        var problem = await Assert.ThrowsAsync<SharedFileException>(() => reader.ReadAsync(new Uri(link), _download, CancellationToken.None));
        Assert.Contains("private network", problem.Message);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("192.0.66.2", true)] // wordpress.com: only 192.0.0 and 192.0.2 are reserved
    [InlineData("198.35.26.96", true)]
    [InlineData("2606:4700::1111", true)]
    [InlineData("10.0.0.5", false)]
    [InlineData("172.18.0.2", false)] // Docker
    [InlineData("100.64.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::ffff:192.168.1.1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("2002:c0a8:0101::1", false)]
    public void OnlyInternetAddresses_ArePublic(string address, bool expected) => Assert.Equal(expected, WebPageReader.IsPublic(IPAddress.Parse(address)));

    [Theory]
    [InlineData("see https://example.com/a, ok", "https://example.com/a")]
    [InlineData("no link", null)]
    public void FindsTheLink(string text, string? link) => Assert.Equal(link, WebPageReader.LinkIn(text)?.OriginalString);
}
