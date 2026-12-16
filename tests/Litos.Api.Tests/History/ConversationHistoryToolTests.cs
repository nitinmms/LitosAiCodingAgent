using System.Text.Json;
using Litos.Agent.Messages;
using Litos.Agent.Session;
using Litos.Agent.Tools;
using Litos.Api.Channels;
using Litos.Api.History;
using Litos.Persistence;

namespace Litos.Api.Tests.History;

public sealed class ConversationHistoryToolTests : IDisposable
{
    // "Now" is 16 Dec 2026, 11:30 in India (06:00 UTC).
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 6, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo India = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "litos-history-tests", Guid.NewGuid().ToString("n"));
    private readonly JsonlTranscriptStore _store;
    private readonly ConversationHistoryTool _tool;

    public ConversationHistoryToolTests()
    {
        _store = new JsonlTranscriptStore(_root);
        _tool = new ConversationHistoryTool(_store, _root, India, () => Now);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private async Task Say(string owner, string session, DateTimeOffset at, ChatMessage message) =>
        await _store.AppendAsync(new SessionOwner(owner), session, TranscriptEntry.FromMessage(message) with { Timestamp = at }, CancellationToken.None);

    private static ChatMessage Litos(string text) => ChatMessage.Assistant([new TextBlock(text)]);

    private async Task SeedAsync()
    {
        // Yesterday (15 Dec) in a car drive, with a web search in between.
        var y = new DateTimeOffset(2026, 12, 15, 4, 0, 0, TimeSpan.Zero); // 09:30 IST
        await Say("voice", "drive-y", y, ChatMessage.User("what is the USD to INR rate today"));
        await Say("voice", "drive-y", y.AddSeconds(5), ChatMessage.ToolResult("c1", ToolResult.Ok("PAGE TEXT FROM THE WEB SEARCH")));
        await Say("voice", "drive-y", y.AddSeconds(8), Litos("About ninety-two rupees."));
        await Say("voice", "drive-y", y.AddMinutes(1), ChatMessage.User("what about Manchester United's transfers"));
        await Say("voice", "drive-y", y.AddMinutes(1).AddSeconds(6), Litos("They want a left-back."));

        // 15 Dec 20:00 UTC is already 16 Dec 01:30 in India: today, not yesterday.
        await Say("telegram", "tg-1", new DateTimeOffset(2026, 12, 15, 20, 0, 0, TimeSpan.Zero), ChatMessage.User("remind me about the CEED exam"));
        await Say("telegram", "tg-1", new DateTimeOffset(2026, 12, 15, 20, 0, 5, TimeSpan.Zero), Litos("It's in about a month."));

        // Three days ago, a web user.
        await Say("0b7c-user", "web-1", new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero), ChatMessage.User("plan my 400 m training"));

        // Long ago: outside the default week.
        await Say("voice", "drive-old", new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero), ChatMessage.User("Manchester United old chat"));
    }

    private async Task<ToolResult> Call(object args) =>
        await _tool.InvokeAsync(JsonSerializer.SerializeToElement(args), CancellationToken.None);

    [Fact]
    public async Task Yesterday_ListsOnlyThatDaysConversations_InLocalTime()
    {
        await SeedAsync();

        var result = await Call(new { action = "list", from = "yesterday" });

        Assert.False(result.IsError, result.Text);
        Assert.Contains("Today is 2026-12-16 (Wednesday), time zone Asia/Kolkata", result.Text);
        Assert.Contains("id voice:drive-y: car voice drive, Tue 2026-12-15 09:30", result.Text);
        Assert.Contains("user: what is the USD to INR rate today", result.Text);
        Assert.DoesNotContain("tg-1", result.Text);  // 01:30 on the 16th in India
        Assert.DoesNotContain("PAGE TEXT", result.Text);
    }

    [Fact]
    public async Task NoDates_ListsTheLastWeek_FromTheAdminsChannels_NewestFirst()
    {
        await SeedAsync();
        await Say("local", "admin-1", new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero), ChatMessage.User("draft the CEED study plan"));

        var text = (await Call(new { action = "list" })).Text;

        var telegram = text.IndexOf("id telegram:tg-1: Telegram chat", StringComparison.Ordinal);
        var voice = text.IndexOf("id voice:drive-y", StringComparison.Ordinal);
        var admin = text.IndexOf("id local:admin-1: web chat (admin)", StringComparison.Ordinal);
        Assert.True(telegram >= 0 && voice > telegram && admin > voice, text);
        Assert.DoesNotContain("drive-old", text);
        Assert.DoesNotContain("0b7c-user", text); // another web user's chat is not the admin's
        Assert.DoesNotContain("400 m", text);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("telegram")]
    [InlineData("voice")]
    public async Task EachOfTheAdminsChannels_SeesTheOthers_ButNotOtherUsers(string caller)
    {
        await SeedAsync();

        var text = await AsOwner(caller, () => Call(new { action = "list" }));

        Assert.Contains("voice:drive-y", text.Text);
        Assert.Contains("telegram:tg-1", text.Text);
        Assert.DoesNotContain("0b7c-user", text.Text);
        Assert.True((await AsOwner(caller, () => Call(new { action = "read", id = "0b7c-user:web-1" }))).IsError);
    }

    [Fact]
    public async Task AWebUser_SeesOnlyTheirOwnConversations()
    {
        await SeedAsync();

        var list = await AsOwner("0b7c-user", () => Call(new { action = "list" }));
        var search = await AsOwner("0b7c-user", () => Call(new { action = "list", query = "manchester" }));
        var own = await AsOwner("0b7c-user", () => Call(new { action = "read", id = "0b7c-user:web-1" }));
        var drive = await AsOwner("0b7c-user", () => Call(new { action = "read", id = "voice:drive-y" }));

        Assert.Contains("id 0b7c-user:web-1: web chat", list.Text);
        Assert.DoesNotContain("voice:", list.Text);
        Assert.DoesNotContain("telegram:", list.Text);
        Assert.Contains(": 0.", search.Text);
        Assert.False(own.IsError, own.Text);
        Assert.Contains("plan my 400 m training", own.Text);
        Assert.True(drive.IsError);
        Assert.DoesNotContain("rupees", drive.Text);
    }

    [Fact]
    public async Task AnotherWebUser_CannotSeeTheFirst()
    {
        await SeedAsync();

        var list = await AsOwner("other-user", () => Call(new { action = "list", from = "2026-12-01", to = "today" }));
        var read = await AsOwner("other-user", () => Call(new { action = "read", id = "0b7c-user:web-1" }));

        Assert.Contains(": 0.", list.Text);
        Assert.True(read.IsError);
    }

    private static async Task<ToolResult> AsOwner(string owner, Func<Task<ToolResult>> call)
    {
        ToolResult? result = null;
        await ChannelContext.RunAsAsync(new SessionOwner(owner), "current", async () => result = await call());
        return result!;
    }

    [Fact]
    public async Task Query_WithNoDates_SearchesTheLastYear()
    {
        await SeedAsync();

        var text = (await Call(new { action = "list", query = "manchester united" })).Text;

        Assert.Contains("voice:drive-y", text);
        Assert.Contains("voice:drive-old", text);
        Assert.Contains("match: what about Manchester United's transfers", text);
        Assert.DoesNotContain("tg-1", text);
    }

    [Fact]
    public async Task Read_GivesUserAndLitosText_WithoutToolOutput()
    {
        await SeedAsync();

        var result = await Call(new { action = "read", id = "voice:drive-y" });

        Assert.False(result.IsError, result.Text);
        Assert.Contains("car voice drive, Tuesday 2026-12-15 09:30", result.Text);
        Assert.Contains("[09:30] User: what is the USD to INR rate today", result.Text);
        Assert.Contains("[09:30] Litos: About ninety-two rupees.", result.Text);
        Assert.Contains("Litos: They want a left-back.", result.Text);
        Assert.DoesNotContain("PAGE TEXT", result.Text);
    }

    [Fact]
    public async Task Read_LongConversation_Pages()
    {
        var at = Now.AddHours(-1);
        for (var i = 0; i < 400; i++)
            await Say("voice", "long", at.AddSeconds(i), ChatMessage.User($"question number {i} " + new string('x', 60)));

        var pages = new List<string>();
        var offset = 0;
        while (true)
        {
            var page = (await Call(new { action = "read", id = "voice:long", offset })).Text;
            pages.Add(page);
            var marker = page.LastIndexOf("(continues: read again with offset ", StringComparison.Ordinal);
            if (marker < 0) break;
            offset = int.Parse(page[(marker + "(continues: read again with offset ".Length)..].TrimEnd(')', '\n', '\r'));
            Assert.True(pages.Count < 10, "too many pages");
        }

        Assert.True(pages.Count >= 2);
        Assert.Contains("question number 0 ", pages[0]);
        Assert.DoesNotContain("question number 399", pages[0]);
        Assert.Contains("question number 399", pages[^1]);
        Assert.Equal(400, string.Concat(pages).Split("question number").Length - 1); // nothing lost or repeated
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("stranger:drive-y")]
    [InlineData("voice:no-such-session")]
    public async Task Read_UnknownIds_AreErrors(string id)
    {
        await SeedAsync();

        Assert.True((await Call(new { action = "read", id })).IsError);
    }

    [Fact]
    public async Task BadDate_AndBadAction_AreErrors()
    {
        Assert.Contains("not a day", (await Call(new { action = "list", from = "last tuesday" })).Text);
        Assert.True((await Call(new { action = "delete" })).IsError);
    }

    [Fact]
    public async Task EmptyStore_ListsNothing()
    {
        var text = (await Call(new { action = "list" })).Text;

        Assert.Contains(": 0.", text);
    }
}
