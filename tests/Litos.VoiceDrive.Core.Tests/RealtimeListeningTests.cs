using System.Text.Json;
using System.Text.Json.Nodes;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>Barge-in on a podcast or show (docs/voice-drive-listening.md): how the conversation opens, answers and closes, with OpenRouter and with Gemini.</summary>
public sealed partial class RealtimeTests
{
    static LocalTool Listen(Func<string, CancellationToken, Task<LocalToolResult>> run) =>
        new("listen", "Play podcasts.", new JsonObject { ["type"] = "object" }, "Use listen for podcasts.", _ => "not live") { RunLive = run };

    static LocalTool Listen(string output, SessionEnd end = SessionEnd.None) => Listen((_, _) => Task.FromResult(new LocalToolResult(output, end)));

    static void CallListen(FakeServer server) => server.Push(server.Gemini
        ? """{"toolCall":{"functionCalls":[{"id":"fc1","name":"listen","args":{"action":"play"}}]}}"""
        : """{"type":"response.function_call_arguments.done","call_id":"c1","name":"listen","arguments":"{\"action\":\"play\"}"}""");

    static void Reply(FakeServer server)
    {
        if (server.Gemini)
        {
            server.Push("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"data":"AAAA"}}]}}}""");
            server.Push("""{"serverContent":{"turnComplete":true}}""");
        }
        else
        {
            server.Push("""{"type":"response.created","response":{"id":"r9"}}""");
            server.Push("""{"type":"response.output_audio.delta","response_id":"r9","delta":"AAAA"}""");
            server.Push("""{"type":"response.done","response":{"id":"r9","status":"completed"}}""");
        }
    }

    static async Task<TestDrive> Awake(FakeServer server, LocalTool tool, Func<string?>? listening = null, Func<(TimeSpan, TimeSpan)?>? quiet = null)
    {
        var drive = new TestDrive(server, options: server.Gemini ? Gemini() : null, localTools: () => [tool], listening: listening, quiet: quiet).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        return drive;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatIsBeingListenedTo_IsInTheInstructions_AtEveryWake(bool gemini)
    {
        var note = "They are at 12:30 of episode one.";
        var server = new FakeServer { Gemini = gemini };
        await using var drive = await Awake(server, Listen("x"), () => note, () => (TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200)));
        Assert.Contains(server.SentMessages, m => m.Contains("They are at 12:30"));

        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby, "closed by itself");
        note = "They are at 14:02 of episode one.";
        drive.Io.SayWakeWord();
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("They are at 14:02")), "the new place");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CarryOn_ClosesTheConversation_WithoutAnotherReply(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        await using var drive = await Awake(server, Listen("Carrying on.", SessionEnd.Now));
        CallListen(server);
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby, "standing by", 4000);
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("Carrying on."));
        Assert.DoesNotContain("tone Sleeping", drive.Io.Script); // the sound coming back says it
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Play_ClosesOnceTheModelHasSaidWhatItIs(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        await using var drive = await Awake(server, Listen("Playing episode one.", SessionEnd.AfterReply));
        CallListen(server);
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("Playing episode one.")), "the result goes back", 4000);
        await Task.Delay(700);
        Assert.Equal(RealtimeState.Active, drive.Drive.State); // still waiting for the reply
        drive.Audio.Playing = true;
        Reply(server);
        await Task.Delay(700);
        Assert.Equal(RealtimeState.Active, drive.Drive.State); // the reply is still being heard
        drive.Audio.Playing = false;
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby, "standing by", 4000);
    }

    [Fact]
    public async Task TalkingOn_KeepsItOpen_AndTheUnansweredCallIsAnswered()
    {
        var server = new FakeServer();
        await using var drive = await Awake(server, Listen("Carrying on.", SessionEnd.Now));
        drive.Audio.Playing = true; // still speaking, so it can't close at once
        CallListen(server);
        await Task.Delay(300);
        server.Push("""{"type":"input_audio_buffer.speech_started","audio_start_ms":100}""");
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("still paused")), "the call is answered");
        drive.Audio.Playing = false;
        server.Push("""{"type":"input_audio_buffer.speech_stopped","audio_end_ms":900}""");
        await Task.Delay(1500);
        Assert.Equal(RealtimeState.Active, drive.Drive.State);
    }

    [Fact]
    public async Task ASlowListenCall_DoesNotHoldUpTheConversation()
    {
        var gate = new TaskCompletionSource<LocalToolResult>();
        var server = new FakeServer();
        await using var drive = await Awake(server, Listen((_, _) => gate.Task), null, () => (TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300)));
        CallListen(server);
        Reply(server);
        await Wait.Until(() => drive.Audio.PlayedChunks > 0, "the reply plays meanwhile");
        await Task.Delay(800);
        Assert.Equal(RealtimeState.Active, drive.Drive.State); // work under way: not quiet
        gate.SetResult(new LocalToolResult("Found it."));
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("Found it.")), "handed over", 4000);
    }

    [Fact]
    public async Task AListenCallThatFails_StillAnswersTheModel()
    {
        var server = new FakeServer();
        await using var drive = await Awake(server, Listen((_, _) => throw new InvalidOperationException("boom")));
        CallListen(server);
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("work just now")), "answered", 4000);
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("boom"));
    }

    [Fact]
    public async Task AFalseWake_ClosesSooner_ThanAPauseInTheTalk()
    {
        var limits = (TimeSpan.FromMinutes(5), TimeSpan.FromMilliseconds(300));
        var quiet = new FakeServer();
        await using (var drive = await Awake(quiet, Listen("x"), null, () => limits))
            await Wait.Until(() => drive.Drive.State == RealtimeState.Standby, "closed: nothing was said", 3000);

        var talked = new FakeServer();
        await using var other = await Awake(talked, Listen("x"), null, () => limits);
        talked.Push("""{"type":"input_audio_buffer.speech_started","audio_start_ms":100}""");
        talked.Push("""{"type":"input_audio_buffer.speech_stopped","audio_end_ms":900}""");
        await Task.Delay(1200);
        Assert.Equal(RealtimeState.Active, other.Drive.State);
    }

    [Fact]
    public void GeminiSetup_HasAVoice_OnlyWhenOneIsAsked()
    {
        Assert.DoesNotContain("speechConfig", GeminiLiveTranslator.Setup(Gemini()));
        var config = JsonDocument.Parse(GeminiLiveTranslator.Setup(Gemini() with { GeminiVoice = "Kore" })).RootElement.GetProperty("setup").GetProperty("generationConfig");
        Assert.Equal("Kore", config.GetProperty("speechConfig").GetProperty("voiceConfig").GetProperty("prebuiltVoiceConfig").GetProperty("voiceName").GetString());
        Assert.Contains("AUDIO", config.GetRawText());
    }
}
