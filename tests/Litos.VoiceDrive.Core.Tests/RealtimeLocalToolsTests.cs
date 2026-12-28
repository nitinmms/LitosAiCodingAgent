using System.Text.Json;
using Litos.VoiceDrive.Core.Realtime;
using Litos.VoiceDrive.Core.Tasks;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>Notes and reminders answered on the phone, and reminders said during a drive (docs/ReadMe_VoiceDrive_PhoneFirst.md Â§4.3).</summary>
public sealed partial class RealtimeTests
{
    static LocalTool Echo(List<string> calls) => new("notes", "The driver's lists.",
        new System.Text.Json.Nodes.JsonObject { ["type"] = "object", ["properties"] = new System.Text.Json.Nodes.JsonObject() },
        "Use notes for the driver's lists.", args => { lock (calls) calls.Add(args); return "Added to the notes list: milk"; });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALocalTool_IsOffered_NotPaired_AndAnsweredOnThePhone(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        var calls = new List<string>();
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null, localTools: () => [Echo(calls)]).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        var setup = server.SentMessages.First(m => m.Contains(gemini ? "\"setup\"" : "session.update"));
        Assert.Contains("\"notes\"", setup);
        Assert.Contains("Use notes for the driver", setup);
        Assert.DoesNotContain("ask_litos", setup); // not paired

        server.Push(gemini
            ? """{"toolCall":{"functionCalls":[{"id":"fc1","name":"notes","args":{"action":"add","text":"milk"}}]}}"""
            : """{"type":"response.function_call_arguments.done","call_id":"c1","name":"notes","arguments":"{\"action\":\"add\",\"text\":\"milk\"}"}""");
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("Added to the notes list: milk")), "the result goes back", 4000);
        Assert.Contains("milk", Assert.Single(calls));
        Assert.Equal(0, drive.Drive.Stats.LitosAsks);
    }

    [Fact]
    public async Task ALocalToolThatThrows_StillAnswersTheModel()
    {
        var server = new FakeServer { Gemini = true };
        var broken = new LocalTool("notes", "d", new System.Text.Json.Nodes.JsonObject { ["type"] = "object" }, "", _ => throw new IOException("disk full"));
        await using var drive = new TestDrive(server, options: Gemini(), localTools: () => [broken]).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        server.Push("""{"toolCall":{"functionCalls":[{"id":"fc1","name":"notes","args":{}}]}}""");
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("IOException") && m.Contains("be saved")), "answered");
    }

    [Fact]
    public async Task TheRealNotesTool_SavesOnThePhone_ThroughGemini()
    {
        var dir = Path.Combine(Path.GetTempPath(), "litos-drive-lists-" + Guid.NewGuid().ToString("N"));
        try
        {
            var lists = new PhoneLists(Path.Combine(dir, "lists.json"), StoppedClock.Monday());
            var server = new FakeServer { Gemini = true };
            await using var drive = new TestDrive(server, options: Gemini(), localTools: () => PhoneTaskTools.Create(lists)).Start();
            drive.Io.SayWakeWord();
            await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
            Assert.Contains("\"type\":\"OBJECT\"", server.SentMessages.First(m => m.StartsWith("{\"setup\"")));

            server.Push("""{"toolCall":{"functionCalls":[{"id":"fc1","name":"remind","args":{"text":"call the CA","time":"18:00"}}]}}""");
            await Wait.Until(() => server.SentMessages.Any(m => m.Contains("Reminder set: call the CA, today at 6 pm")), "set");
            Assert.Equal("call the CA", Assert.Single(lists.Open("notes")).Item.Text);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AReminder_DuringAConversation_IsSaidAtThePause()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        drive.Drive.Remind("call the CA");
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("A reminder the driver set is due now: \\u0022call the CA\\u0022")
            || m.Contains("A reminder the driver set is due now: \\\"call the CA\\\"")), "handed over", 4000);
        Assert.Equal(1, server.Connects);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReminder_WhileStandingBy_Chimes_AndOpensAConversationToSayIt(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null).Start();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby && drive.Io.WakeWaits == 1, "standing by");

        drive.Drive.Remind("call the CA");
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "opens without the wake word");
        Assert.Contains("tone Reminder", drive.Io.Script);
        var setup = server.SentMessages.First(m => m.Contains(gemini ? "\"setup\"" : "session.update"));
        Assert.Contains("a reminder the driver set came due", setup);
        Assert.Contains("call the CA", setup);
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("Tell the driver now")), "the model is told to say it", 4000);
    }

    [Fact]
    public async Task AReminder_OnAPhoneCall_WaitsForTheCallToEnd()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby && drive.Io.WakeWaits == 1, "standing by");
        drive.Drive.CallStarted();
        await Task.Delay(300);
        drive.Drive.Remind("call the CA");
        await Task.Delay(500);
        Assert.Equal(0, server.Connects); // not during the call

        drive.Drive.CallEnded();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "said once the call is over");
        Assert.Contains("call the CA", server.SentMessages.First(m => m.Contains("session.update")));
    }

    [Fact]
    public void Guidance_NotPaired_StillCarriesTheLocalTools_AndAskLitosNoLongerKeepsNotes()
    {
        var tool = Echo([]);
        var notPaired = new RealtimeOptions { LocalTools = [tool] };
        Assert.Contains("Use notes for the driver's lists.", notPaired.FullInstructions);
        var paired = notPaired with { AskLitos = true };
        Assert.Contains("Use notes for the driver's lists.", paired.FullInstructions);
        Assert.DoesNotContain("to-do", paired.FullInstructions.Replace("Use notes for the driver's lists.", ""));
        var tools = RealtimeTools.OpenRouter(paired).Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["ask_litos", "notes", "stand_by"], tools);
    }
}
