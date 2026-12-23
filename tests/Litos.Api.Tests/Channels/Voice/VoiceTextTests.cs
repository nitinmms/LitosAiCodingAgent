using Litos.Agent.Messages;
using Litos.Agent.Streaming;
using Litos.Api.Channels.Voice;
using Litos.VoiceDrive.Contracts;
using System.Text.Json;

namespace Litos.Api.Tests.Channels.VoiceDrive;

public class SentenceChunkerTests
{
    private DateTimeOffset _now = new(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);

    private SentenceChunker Create() => new(() => _now);

    [Fact]
    public void Append_EmitsEachCompleteSentence_KeepsTheUnfinishedRest()
    {
        var chunker = Create();

        var sentences = chunker.Append("The total for March is 4,200 dollars. April is higher at 5,100 dollars! And May");

        Assert.Equal(["The total for March is 4,200 dollars.", "April is higher at 5,100 dollars!"], sentences);
        Assert.Equal(["And May"], chunker.Flush());
    }

    [Fact]
    public void Append_SentenceSplitAcrossDeltas_EmitsOnceTheBoundaryArrives()
    {
        var chunker = Create();

        Assert.Empty(chunker.Append("Your invoice total is "));
        Assert.Empty(chunker.Append("ninety-two dollars."));
        Assert.Equal(["Your invoice total is ninety-two dollars."], chunker.Append(" Next"));
    }

    [Fact]
    public void Append_ShortSentence_WaitsAndJoinsTheNextOne()
    {
        var chunker = Create();

        var sentences = chunker.Append("Sure. I'll check the spreadsheet for you now. ");

        Assert.Equal(["Sure. I'll check the spreadsheet for you now."], sentences);
    }

    [Fact]
    public void Append_DecimalPoint_IsNotASentenceBoundary()
    {
        var chunker = Create();

        Assert.Empty(chunker.Append("The average comes to 3.75 hours per"));
    }

    [Fact]
    public void Append_LineBreak_EndsASentence()
    {
        var chunker = Create();

        Assert.Equal(["Here is what I found in the folder"], chunker.Append("Here is what I found in the folder\nMore"));
    }

    [Fact]
    public void FlushStale_TextWaitingTooLong_ReleasedUpToTheLastWholeWord()
    {
        var chunker = Create();
        chunker.Append("This is a long sentence that keeps going without any end in sig");

        Assert.Empty(chunker.FlushStale());
        _now = _now.AddSeconds(2);

        Assert.Equal(["This is a long sentence that keeps going without any end in"], chunker.FlushStale());
        Assert.Equal(["sig"], chunker.Flush());
    }

    [Fact]
    public void Flush_NothingBuffered_ReturnsNothing() => Assert.Empty(Create().Flush());

    [Fact]
    public void Append_DevanagariAnswer_EachDandaEndsASentence()
    {
        var chunker = Create();

        var sentences = chunker.Append("दिल्ली में आज धूप है और मौसम साफ़ है। तापमान बीस डिग्री के आसपास रहेगा।शाम को हल्की हवा चलेगी।");

        Assert.Equal(
            ["दिल्ली में आज धूप है और मौसम साफ़ है।", "तापमान बीस डिग्री के आसपास रहेगा।", "शाम को हल्की हवा चलेगी।"],
            sentences);
    }

    [Fact]
    public void Append_ShortFirstSentence_GoesAtOnce_LaterShortOnesStillWait()
    {
        var chunker = Create();

        Assert.Equal(["Sure, checking."], chunker.Append("Sure, checking. The weather"));
        Assert.Empty(chunker.Append(" is hot. It is"));
    }

    [Fact]
    public void Append_NumberedList_TheNumberStaysWithItsItem()
    {
        var chunker = Create();

        var sentences = chunker.Append("Here are three tips for driving in heavy rain: slow down\n1. Keep your distance from the car ahead.\n2. Use");

        Assert.Equal(["Here are three tips for driving in heavy rain: slow down", "1. Keep your distance from the car ahead."], sentences);
    }

    [Fact]
    public void Append_NumberEndingASentence_StillEndsIt()
    {
        var chunker = Create();

        Assert.Equal(["The answer you are after is 42."], chunker.Append("The answer you are after is 42. Next"));
    }

    [Fact]
    public void Flush_StartsANewMessage_WhoseFirstSentenceMayBeShortAgain()
    {
        var chunker = Create();
        chunker.Append("Here is the long first sentence of the answer. ");
        chunker.Flush();

        Assert.Equal(["All done now."], chunker.Append("All done now. More"));
    }
}

public class SpeakableTextTests
{
    [Theory]
    [InlineData("**Total:** 4,200 dollars.", "Total: 4,200 dollars.")]
    [InlineData("## Summary of March", "Summary of March")]
    [InlineData("- First item is rent.", "First item is rent.")]
    [InlineData("2. Second item is food.", "Second item is food.")]
    [InlineData("See [the report](https://example.com/r.pdf) for more.", "See the report for more.")]
    [InlineData("It's on https://www.bbc.co.uk/news/123 today.", "It's on bbc.co.uk today.")]
    [InlineData("Run `sum.py` again.", "Run sum.py again.")]
    [InlineData("This is *really* big.", "This is really big.")]
    public void Clean_RemovesMarkdownSyntax(string input, string expected) =>
        Assert.Equal(expected, SpeakableText.Clean(input));

    [Fact]
    public void Clean_TableRows_BecomeCommaLists_SeparatorDropped()
    {
        var text = "| Month | Total |\n|---|---|\n| March | 4200 |";

        Assert.Equal("Month, Total. March, 4200.", SpeakableText.Clean(text));
    }

    [Fact]
    public void Clean_OnlyMarkup_ReturnsEmpty() => Assert.Equal("", SpeakableText.Clean("---\n|---|---|"));
}

public class CodeFenceStripperTests
{
    [Fact]
    public void Feed_CodeBlock_ReplacedByOnePointerToTheLog()
    {
        var stripper = new CodeFenceStripper();

        var text = stripper.Feed("Here it is: ```python\nprint(1)\n``` Done.");

        Assert.Equal("Here it is: " + CodeFenceStripper.Placeholder + " Done.", text);
    }

    [Fact]
    public void Feed_FenceSplitAcrossDeltas_StillRemoved()
    {
        var stripper = new CodeFenceStripper();

        var output = stripper.Feed("Script: `") + stripper.Feed("``x = 1``") + stripper.Feed("` after.") + stripper.Finish();

        Assert.Equal("Script: " + CodeFenceStripper.Placeholder + " after.", output);
    }

    [Fact]
    public void Feed_SecondCodeBlock_SaysThePointerOnlyOnce()
    {
        var stripper = new CodeFenceStripper();

        var output = stripper.Feed("A ```a``` B ```b``` C");

        Assert.Equal("A " + CodeFenceStripper.Placeholder + " B  C", output);
    }

    [Fact]
    public void Finish_InsideAnUnclosedFence_SaysNothingMore()
    {
        var stripper = new CodeFenceStripper();

        Assert.Equal("A " + CodeFenceStripper.Placeholder, stripper.Feed("A ```code that never"));
        Assert.Equal("", stripper.Feed(" closes `"));
        Assert.Equal("", stripper.Finish());
    }
}

public class VoiceReplyComposerTests
{
    private DateTimeOffset _now = new(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);

    private VoiceReplyComposer Create() => new(() => _now);

    private static ToolCallStarted Tool(string name) => new("call-1", name);

    private static MessageCompleted Completed() =>
        new(ChatMessage.Assistant([new TextBlock("x")]), new UsageInfo(1, 1));

    [Fact]
    public void ModelNarratesBeforeTheTool_NoGenericToolLine()
    {
        var composer = Create();
        var replies = new List<ComposedReply>();

        replies.AddRange(composer.OnEvent(new TextDelta("Let me check that spreadsheet")));
        replies.AddRange(composer.OnEvent(Tool("shell")));
        replies.AddRange(composer.OnEvent(new TextDelta("The total is **4,200** dollars.")));
        replies.AddRange(composer.OnEvent(Completed()));

        Assert.Equal(
        [
            new ComposedReply(VoiceReplyTypes.Say, "Let me check that spreadsheet"),
            new ComposedReply(VoiceReplyTypes.Say, "The total is 4,200 dollars."),
        ], replies);
        Assert.True(composer.SaidAnything);
    }

    [Fact]
    public void SilentToolCall_GetsTheToolLine_AndNarrationCountsTowardTheGap()
    {
        var composer = Create();

        Assert.Equal([new ComposedReply(VoiceReplyTypes.Tool, "Let me work that out.")], composer.OnEvent(Tool("shell")));

        _now = _now.AddSeconds(6);
        composer.OnEvent(new TextDelta("Now I'll read the totals file"));
        composer.OnEvent(Tool("read_file")); // narrated: no tool line, but it resets the gap
        _now = _now.AddSeconds(2);

        Assert.Empty(composer.OnEvent(Tool("shell")));
    }

    [Fact]
    public void ToolLines_AtMostOneEveryFiveSeconds()
    {
        var composer = Create();

        Assert.Single(composer.OnEvent(Tool("read_file")));
        _now = _now.AddSeconds(2);
        Assert.Empty(composer.OnEvent(Tool("shell")));
        _now = _now.AddSeconds(4);
        Assert.Equal([new ComposedReply(VoiceReplyTypes.Tool, "Let me work that out.")], composer.OnEvent(Tool("shell")));
    }

    private string? Line(VoiceReplyComposer composer, string tool, int afterSeconds)
    {
        _now = _now.AddSeconds(afterSeconds);
        return composer.OnEvent(Tool(tool)).SingleOrDefault()?.Text;
    }

    [Fact]
    public void LongPdfTask_SaysProgressOnThePdf_NotTheSameLineEveryStep()
    {
        // The 2026-12-16 file test: eight steps about 9 s apart, then the send.
        var composer = new VoiceReplyComposer(() => _now,
            "make a one page PDF with five quick tips for staying alert on a long drive and send it to my phone");

        string?[] said =
        [
            Line(composer, "shell", 0),
            Line(composer, "shell", 9),
            Line(composer, "shell", 9),
            Line(composer, "write_file", 9),
            Line(composer, "shell", 9),
            Line(composer, "shell", 9),
            Line(composer, "shell", 9),
            Line(composer, "send_to_phone", 2),
        ];

        string?[] expected =
        [
            "Working on the PDF now.",
            null,
            "Still working on the PDF.",
            null,
            "The PDF is coming along.",
            null,
            "Making progress on the PDF.",
            "Sending the PDF to your phone now.",
        ];
        Assert.Equal((IEnumerable<string?>)expected, said);
    }

    [Fact]
    public void ProgressLines_WithNoSubject_TakeTurns()
    {
        var composer = Create();

        Assert.Equal("Let me work that out.", Line(composer, "shell", 0));
        Assert.Equal("Still working on it.", Line(composer, "shell", 12));
        Assert.Equal("Making progress.", Line(composer, "edit_file", 12));
        Assert.Equal("Still on it, thanks for waiting.", Line(composer, "shell", 12));
        Assert.Equal("Still working on it.", Line(composer, "shell", 12));
    }

    [Fact]
    public void ANewKindOfStep_GetsItsOwnLine_AfterTheShortGap()
    {
        var composer = new VoiceReplyComposer(() => _now, "make a spreadsheet of my fuel costs");

        Assert.Equal("Working on the spreadsheet now.", Line(composer, "shell", 0));
        Assert.Equal("Let me look that up.", Line(composer, "web_search", 6));
        Assert.Null(Line(composer, "web_search", 6));
        Assert.Equal("Still working on the spreadsheet.", Line(composer, "shell", 6));
    }

    [Fact]
    public void AMemoryCheckFirst_StillNamesThePdf_OnTheFirstWorkingStep()
    {
        var composer = new VoiceReplyComposer(() => _now, "make a PDF with three tips for driving in heavy rain");

        Assert.Equal("Let me check what I remember.", Line(composer, "mcp__memory__memory_search", 0));
        Assert.Equal("Working on the PDF now.", Line(composer, "shell", 12));
        Assert.Equal("Still working on the PDF.", Line(composer, "shell", 12));
    }

    [Theory]
    [InlineData("conversation_history", "Let me look back at our conversations.")]
    [InlineData("mcp__memory__memory_search", "Let me check what I remember.")]
    [InlineData("mcp__memory__memory_store", "Let me remember that.")]
    [InlineData("send_to_phone", "Sending it to your phone now.")]
    [InlineData("some_new_tool", "One moment.")]
    public void ToolLines_ForOtherTools(string tool, string line) => Assert.Equal(line, ToolLines.For(tool));

    [Theory]
    [InlineData("notes", true)] // returns at once: "Noted" comes from the model, not "One moment."
    [InlineData("start_background_job", true)]
    [InlineData("shell", false)]
    public void ToolLines_QuietTools(string tool, bool quiet) => Assert.Equal(quiet, ToolLines.IsQuiet(tool));

    [Theory]
    [InlineData("make a PDF of that and send it to me", "the PDF")]
    [InlineData("put my fuel costs in an Excel sheet", "the spreadsheet")]
    [InlineData("can you make slides for Monday?", "the slides")]
    [InlineData("draw a chart of the rupee this year", "the chart")]
    [InlineData("write a letter to the school", "the document")]
    [InlineData("what's the weather in Pune", null)]
    [InlineData("tell me about the wordle craze", null)] // whole words only
    [InlineData(null, null)]
    public void SubjectOf_ReadsWhatIsBeingMade(string? request, string? subject) => Assert.Equal(subject, ToolLines.SubjectOf(request));

    [Fact]
    public void Error_SaysTheFixedErrorText()
    {
        var composer = Create();

        var replies = composer.OnEvent(new ErrorOccurred(new InvalidOperationException("provider 500 with internals")));

        Assert.Equal([new ComposedReply(VoiceReplyTypes.Error, VoiceReplyComposer.ErrorText)], replies);
    }

    [Fact]
    public void Heartbeat_ReleasesALongRunOnSentence()
    {
        var composer = Create();
        Assert.Empty(composer.OnEvent(new TextDelta("This answer is taking a while to reach any full stop at")));

        _now = _now.AddSeconds(2);

        var replies = composer.OnEvent(new StreamHeartbeat());
        Assert.Equal([new ComposedReply(VoiceReplyTypes.Say, "This answer is taking a while to reach any full stop")], replies);
    }

    [Fact]
    public void StillStreaming_ALongRunOnSentenceGoesOutOnceStale()
    {
        var composer = Create();
        Assert.Empty(composer.OnEvent(new TextDelta("This answer keeps streaming without reaching")));

        _now = _now.AddSeconds(2);

        var replies = composer.OnEvent(new TextDelta(" any full stop for a long"));
        Assert.Equal([new ComposedReply(VoiceReplyTypes.Say, "This answer keeps streaming without reaching any full stop for a")], replies);
    }

    [Fact]
    public void Tick_ReleasesTextThatStoppedArrivingMidSentence()
    {
        var composer = Create();
        composer.OnEvent(new TextDelta("The model went quiet in the middle of this sen"));
        Assert.Empty(composer.Tick());

        _now = _now.AddSeconds(2);

        Assert.Equal([new ComposedReply(VoiceReplyTypes.Say, "The model went quiet in the middle of this")], composer.Tick());
    }

    [Theory]
    [InlineData(VoiceJobTools.StartName)]
    [InlineData(VoiceJobTools.ListName)]
    [InlineData(VoiceJobTools.StopName)]
    public void BackgroundJobTools_HaveNoToolLine(string tool)
    {
        var composer = Create();

        Assert.Empty(composer.OnEvent(Tool(tool)));
        Assert.False(composer.SaidAnything);
    }

    [Fact]
    public void Finish_SaysWhatIsLeft()
    {
        var composer = Create();
        composer.OnEvent(new TextDelta("Done"));

        Assert.Equal([new ComposedReply(VoiceReplyTypes.Say, "Done")], composer.Finish());
    }

    [Fact]
    public void NothingSpeakable_SaidAnythingStaysFalse()
    {
        var composer = Create();
        composer.OnEvent(new TextDelta("```\ncode only\n```"));
        composer.OnEvent(Completed());

        // The code pointer is speech, so this turn did say something.
        Assert.True(composer.SaidAnything);

        var silent = Create();
        silent.OnEvent(new ToolCallResult("c", "read_file", Litos.Agent.Tools.ToolResult.Ok("x")));
        Assert.Empty(silent.Finish());
        Assert.False(silent.SaidAnything);
    }
}

public class VoiceContractsTests
{
    [Fact]
    public void Request_RoundTripsThroughJson()
    {
        var request = VoiceRequest.Turn("dev", "ses", "turn-1", "what's the total", new DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero));

        var json = VoiceProtocol.Serialize(request);

        Assert.Contains("\"type\":\"turn\"", json);
        Assert.Equal(request, VoiceProtocol.TryDeserialize<VoiceRequest>(json));
    }

    [Fact]
    public void Reply_WithNoText_LeavesTextOutOfTheJson()
    {
        var json = VoiceProtocol.Serialize(new VoiceReply(1, VoiceReplyTypes.Ack, "t", 0, null));

        Assert.DoesNotContain("text", json);
    }

    [Fact]
    public void DeduplicationIds_TurnUsesItsId_OtherTypesAreDistinct()
    {
        var at = DateTimeOffset.UtcNow;
        Assert.Equal("t1", VoiceRequest.Turn("d", "s", "t1", "x", at).DeduplicationId);
        Assert.Equal("t1:cancel", VoiceRequest.Cancel("d", "s", "t1", at).DeduplicationId);
        Assert.Equal("t1:3", new VoiceReply(1, VoiceReplyTypes.Say, "t1", 3, "x").DeduplicationId);
    }

    [Fact]
    public void TryDeserialize_Junk_ReturnsNull() => Assert.Null(VoiceProtocol.TryDeserialize<VoiceRequest>("not json"));

    [Theory]
    [InlineData("https://sqs.us-east-1.amazonaws.com/186959042240/litos-voice-requests.fifo", "us-east-1")]
    [InlineData("https://sqs.ap-south-1.amazonaws.com/1/q.fifo", "ap-south-1")]
    [InlineData("https://example.com/q", null)]
    [InlineData("not a url", null)]
    [InlineData(null, null)]
    public void RegionFromQueueUrl(string? url, string? expected) =>
        Assert.Equal(expected, VoiceProtocol.RegionFromQueueUrl(url));

    [Fact]
    public void PairingPayload_RoundTrips()
    {
        var payload = new VoicePairingPayload(1, "https://sqs.us-east-1.amazonaws.com/1/a.fifo", "https://sqs.us-east-1.amazonaws.com/1/b.fifo", "dev", "AKIA", "secret");

        var json = VoiceProtocol.Serialize(payload);

        Assert.Equal(payload, JsonSerializer.Deserialize<VoicePairingPayload>(json, VoiceProtocol.JsonOptions));
    }
}
