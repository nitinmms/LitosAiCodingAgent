using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Litos.VoiceDrive.Contracts;
using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Core.Tests;

/// <summary>
/// The speech-to-speech car check (docs/ReadMe_VoiceDrive_S2S.md, M0): protocol, handshake, and the drive's wake →
/// connect → talk → idle close cycle. Server events are shaped as the live OpenRouter/Fish probe of 2026-12-18 sent them.
/// </summary>
public sealed partial class RealtimeTests
{
    // ---------- protocol ----------

    [Fact]
    public void SessionUpdate_NeverAsksForInputTranscription_AndSetsPcmBothWays()
    {
        // OpenRouter refuses audio.input.transcription with unsupported_option and then applies none of the update.
        var json = JsonDocument.Parse(RealtimeProtocol.SessionUpdate(new RealtimeOptions { Eagerness = "low" })).RootElement;
        var session = json.GetProperty("session");
        var input = session.GetProperty("audio").GetProperty("input");
        Assert.Equal("session.update", json.GetProperty("type").GetString());
        Assert.False(input.TryGetProperty("transcription", out _));
        Assert.Equal(24000, input.GetProperty("format").GetProperty("rate").GetInt32());
        Assert.Equal("low", input.GetProperty("turn_detection").GetProperty("eagerness").GetString());
        Assert.Equal("audio/pcm", session.GetProperty("audio").GetProperty("output").GetProperty("format").GetProperty("type").GetString());
    }

    [Fact]
    public void SessionUpdate_SendsFishSettingsOnlyToFish()
    {
        static bool HasFish(RealtimeOptions o) =>
            JsonDocument.Parse(RealtimeProtocol.SessionUpdate(o)).RootElement.GetProperty("session").TryGetProperty("fish", out _);
        Assert.True(HasFish(new RealtimeOptions()));
        Assert.False(HasFish(new RealtimeOptions { Model = "google/gemini-3.8-live" }));
        Assert.Equal("wss://openrouter.ai/api/alpha/realtime?model=google%2Fgemini-3.8-live", new RealtimeOptions { Model = "google/gemini-3.8-live" }.Url.ToString());
    }

    [Fact]
    public void Parse_ReadsTheProbesEvents()
    {
        Assert.Equal(new RealtimeEvent.SpeechStarted(526, "item_9c"),
            RealtimeProtocol.Parse("""{"type":"input_audio_buffer.speech_started","event_id":"e1","audio_start_ms":526,"item_id":"item_9c"}"""));
        Assert.Equal(new RealtimeEvent.ResponseCreated("resp_1"),
            RealtimeProtocol.Parse("""{"type":"response.created","response":{"id":"resp_1","status":"in_progress"}}"""));
        Assert.Equal(new RealtimeEvent.ResponseDone("resp_5", "cancelled", "turn_detected"),
            RealtimeProtocol.Parse("""{"type":"response.done","response":{"id":"resp_5","status":"cancelled","status_details":{"type":"cancelled","reason":"turn_detected"}}}"""));
        Assert.Equal(new RealtimeEvent.FunctionCall("call_28", "get_time", "{}"),
            RealtimeProtocol.Parse("""{"type":"response.function_call_arguments.done","call_id":"call_28","name":"get_time","arguments":"{}"}"""));
        var audio = Assert.IsType<RealtimeEvent.AudioDelta>(
            RealtimeProtocol.Parse("""{"type":"response.output_audio.delta","response_id":"resp_1","delta":"AQID"}"""));
        Assert.Equal([1, 2, 3], audio.Pcm);
        var error = Assert.IsType<RealtimeEvent.Error>(RealtimeProtocol.Parse(
            """{"type":"error","error":{"type":"invalid_request_error","code":"unsupported_option","message":"no","param":"session.audio.input.transcription"}}"""));
        Assert.Equal("unsupported_option", error.Code);
        Assert.IsType<RealtimeEvent.Other>(RealtimeProtocol.Parse("""{"type":"conversation.item.added"}"""));
    }

    [Fact]
    public void FunctionOutput_IsAStringOutput_ForTheSameCallId()
    {
        var item = JsonDocument.Parse(RealtimeProtocol.FunctionOutput("call_x", "{\"a\":1}")).RootElement.GetProperty("item");
        Assert.Equal("function_call_output", item.GetProperty("type").GetString());
        Assert.Equal("call_x", item.GetProperty("call_id").GetString());
        Assert.Equal(JsonValueKind.String, item.GetProperty("output").ValueKind);
    }

    // ---------- client ----------

    [Fact]
    public async Task Connect_DoesTheHandshake_ThenSendsAudio()
    {
        var server = new FakeServer();
        await using var client = RealtimeSessionBase.Create(new RealtimeOptions(), server, _ => { });
        Assert.IsType<OpenRouterRealtimeSession>(client);
        await client.ConnectAsync("sk-test", CancellationToken.None);

        Assert.Equal("Bearer sk-test", server.Headers["Authorization"]);
        Assert.Equal("openrouter.ai", server.Url!.Host);
        Assert.Equal("session.update", server.SentTypes[0]);
        client.SendAudio(new byte[960]);
        await Wait.Until(() => server.SentTypes.Contains("input_audio_buffer.append"), "audio is sent");
    }

    [Fact]
    public async Task Connect_FailsWhenSetupIsRefused()
    {
        var server = new FakeServer { RefuseUpdate = true };
        await using var client = RealtimeSessionBase.Create(new RealtimeOptions(), server, _ => { });
        var ex = await Assert.ThrowsAsync<RealtimeSetupException>(() => client.ConnectAsync("k", CancellationToken.None));
        Assert.Contains("unsupported_option", ex.Message);
    }

    // ---------- Gemini Live ----------

    static RealtimeOptions Gemini(string eagerness = "auto") =>
        new() { Provider = RealtimeProvider.Gemini, Model = "gemini-3.8-live", Eagerness = eagerness, IdleTimeout = TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromSeconds(5) };

    [Fact]
    public void GeminiSetup_AsksForAudio_BothTranscripts_AndTheModel()
    {
        var setup = JsonDocument.Parse(GeminiLiveTranslator.Setup(Gemini("high"))).RootElement.GetProperty("setup");
        Assert.Equal("models/gemini-3.8-live", setup.GetProperty("model").GetString());
        Assert.Equal("AUDIO", setup.GetProperty("generationConfig").GetProperty("responseModalities")[0].GetString());
        Assert.True(setup.TryGetProperty("inputAudioTranscription", out _));
        Assert.True(setup.TryGetProperty("outputAudioTranscription", out _));
        Assert.Equal("END_SENSITIVITY_HIGH", setup.GetProperty("realtimeInputConfig").GetProperty("automaticActivityDetection").GetProperty("endOfSpeechSensitivity").GetString());
        Assert.False(JsonDocument.Parse(GeminiLiveTranslator.Setup(Gemini())).RootElement.GetProperty("setup").TryGetProperty("realtimeInputConfig", out _));
        Assert.StartsWith("wss://generativelanguage.googleapis.com/", Gemini().Url.ToString());
        Assert.Null(Gemini().HourlyPrice); // billed by tokens
    }

    [Fact]
    public void GeminiMessages_BecomeTheSameEventsAsOpenRouters()
    {
        var t = new GeminiLiveTranslator();
        Assert.Equal([new RealtimeEvent.SpeechStarted(280, null)], t.Translate("""{"voiceActivity":{"type":"ACTIVITY_START","audioOffset":"0.280s"}}"""));
        Assert.Equal([new RealtimeEvent.InputTranscript(" What time")], t.Translate("""{"serverContent":{"inputTranscription":{"text":" What time"}}}"""));

        var first = t.Translate("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"mimeType":"audio/pcm;rate=24000","data":"AQID"}}]}}}""").ToList();
        Assert.Equal(new RealtimeEvent.ResponseCreated("g1"), first[0]);
        Assert.Equal([1, 2, 3], Assert.IsType<RealtimeEvent.AudioDelta>(first[1]).Pcm);
        Assert.Equal([new RealtimeEvent.TranscriptDelta("g1", "It's ")], t.Translate("""{"serverContent":{"outputTranscription":{"text":"It's "}}}"""));
        t.Translate("""{"serverContent":{"outputTranscription":{"text":"noon."}}}""").ToList();
        Assert.Equal([new RealtimeEvent.TranscriptDone("g1", "It's noon."), new RealtimeEvent.ResponseDone("g1", "completed", null)],
            t.Translate("""{"serverContent":{"turnComplete":true}}"""));

        t.Translate("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"data":"AA=="}}]}}}""").ToList();
        Assert.Equal([new RealtimeEvent.ResponseDone("g2", "cancelled", "turn_detected")], t.Translate("""{"serverContent":{"interrupted":true}}"""));
        Assert.Empty(t.Translate("""{"serverContent":{"turnComplete":true}}""").OfType<RealtimeEvent.ResponseDone>()); // no turn open

        Assert.Equal([new RealtimeEvent.FunctionCall("fc1", "ask_litos", """{"task":"x"}""")],
            t.Translate("""{"toolCall":{"functionCalls":[{"id":"fc1","name":"ask_litos","args":{"task":"x"}}]}}"""));
        Assert.IsType<RealtimeEvent.Other>(Assert.Single(t.Translate("""{"sessionResumptionUpdate":{}}""")));
        Assert.IsType<RealtimeEvent.Other>(Assert.Single(t.Translate("{}")));
    }

    [Fact]
    public void GeminiFunctionOutput_WrapsTheStringInAnObject()
    {
        var response = JsonDocument.Parse(GeminiLiveTranslator.FunctionOutput("fc1", "ask_litos", "done")).RootElement
            .GetProperty("toolResponse").GetProperty("functionResponses")[0];
        Assert.Equal("fc1", response.GetProperty("id").GetString());
        Assert.Equal("ask_litos", response.GetProperty("name").GetString());
        Assert.Equal("done", response.GetProperty("response").GetProperty("output").GetString());
    }

    [Fact]
    public async Task GeminiConnect_SendsTheKeyAsAHeader_AndWaitsForSetupComplete()
    {
        var server = new FakeServer { Gemini = true };
        await using var client = RealtimeSessionBase.Create(Gemini(), server, _ => { });
        Assert.IsType<GeminiLiveSession>(client);
        await client.ConnectAsync("g-key", CancellationToken.None);
        Assert.Equal("g-key", server.Headers["x-goog-api-key"]);
        Assert.False(server.Headers.ContainsKey("Authorization"));
        client.SendAudio(new byte[960]);
        await Wait.Until(() => server.SentKeys.Contains("realtimeInput"), "audio is sent");
        Assert.Equal("setup", server.SentKeys[0]);
    }

    [Fact]
    public async Task GeminiConnect_FailsWhenSetupIsRefused()
    {
        var server = new FakeServer { Gemini = true, RefuseUpdate = true };
        await using var client = RealtimeSessionBase.Create(Gemini(), server, _ => { });
        var ex = await Assert.ThrowsAsync<RealtimeSetupException>(() => client.ConnectAsync("k", CancellationToken.None));
        Assert.Contains("not found", ex.Message);
    }

    [Fact]
    public async Task GeminiDrive_UsesTheGeminiKey_HearsTheDriver_AndLeavesCostToTheProvider()
    {
        var server = new FakeServer { Gemini = true };
        RealtimeProvider? askedFor = null;
        await using var drive = new TestDrive(server, options: Gemini(), keyFor: p => { askedFor = p; return "g-key"; }).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        Assert.Equal(RealtimeProvider.Gemini, askedFor);

        server.Push("""{"serverContent":{"inputTranscription":{"text":"What's the "}}}""");
        server.Push("""{"serverContent":{"inputTranscription":{"text":"time?"}}}""");
        server.Push("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"data":"AAAA"}}]}}}""");
        server.Push("""{"serverContent":{"outputTranscription":{"text":"It's noon."}}}""");
        server.Push("""{"serverContent":{"turnComplete":true}}""");
        await Wait.Until(() => drive.Said.Contains("It's noon."), "the reply's words");
        Assert.Contains("What's the time?", drive.Heard);
        Assert.Equal(1, drive.Audio.PlayedChunks);

        server.Push("""{"toolCall":{"functionCalls":[{"id":"fc9","name":"ask_litos","args":{}}]}}""");
        await Wait.Until(() => server.SentKeys.Contains("toolResponse"), "the call is answered");

        await drive.DisposeAsync();
        Assert.Null(drive.Drive.Stats.EstimatedUsd);
    }

    [Fact]
    public void HourlyPrice_IsOnlyWhatTheProvidersApiStated()
    {
        Assert.Null(new RealtimeOptions().HourlyPrice); // no price table in code: unknown until the API gives one
        Assert.Equal(1.2m, new RealtimeOptions { UsdPerHour = 1.2m }.HourlyPrice);
    }

    // ---------- tools: Google Search (Gemini only) and ask_litos (every provider) ----------

    [Fact]
    public void Tools_GeminiGetsSearchAndAskLitos_OpenRouterGetsAskLitosOnly()
    {
        var gemini = JsonDocument.Parse(GeminiLiveTranslator.Setup(Gemini() with { AskLitos = true })).RootElement.GetProperty("setup");
        var tools = gemini.GetProperty("tools");
        Assert.True(tools[0].TryGetProperty("googleSearch", out _));
        Assert.Equal(["ask_litos", "stand_by"], tools[1].GetProperty("functionDeclarations").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        var said = gemini.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString()!;
        Assert.Contains("Google Search", said);
        Assert.Contains("If Google Search doesn't give a clear answer, call ask_litos", said);

        var openRouter = JsonDocument.Parse(RealtimeProtocol.SessionUpdate(new RealtimeOptions { AskLitos = true })).RootElement.GetProperty("session");
        var orTools = openRouter.GetProperty("tools").EnumerateArray().ToList();
        Assert.All(orTools, t => Assert.Equal("function", t.GetProperty("type").GetString()));
        Assert.Equal(["ask_litos", "stand_by"], orTools.Select(t => t.GetProperty("name").GetString()));
        var instructions = openRouter.GetProperty("instructions").GetString()!;
        Assert.DoesNotContain("Google Search", instructions); // OpenRouter has no search: facts go to Litos
        Assert.Contains("aren't sure of a fact", instructions);
    }

    [Fact]
    public void Guidance_WithGoogleSearch_SearchesItselfRatherThanAskingLitos()
    {
        var options = new RealtimeOptions { Provider = RealtimeProvider.Gemini, AskLitos = true, GoogleSearch = true };
        Assert.Contains("check with Google Search yourself before answering: don't hand a question you can search to ask_litos", options.FullInstructions);
        Assert.DoesNotContain("search the web", options.FullInstructions); // Litos isn't offered as the way to search
        Assert.DoesNotContain("search the web", JsonDocument.Parse(GeminiLiveTranslator.Setup(options)).RootElement.GetRawText());
    }

    [Theory]
    [InlineData(RealtimeProvider.Gemini)]
    [InlineData(RealtimeProvider.OpenRouter)]
    public void Guidance_SaysWhatLitosCanDo_OrThatItNeedsAKey(RealtimeProvider provider)
    {
        var withLitos = new RealtimeOptions { Provider = provider, AskLitos = true }.FullInstructions;
        Assert.Contains("make documents, PDFs, spreadsheets, slides and pictures on the driver's phone", withLitos);
        Assert.Contains("Never say you can't do or send something before asking Litos", withLitos);
        Assert.DoesNotContain("key for Litos is needed", withLitos);
        Assert.DoesNotContain("PC", withLitos);

        var without = new RealtimeOptions { Provider = provider }.FullInstructions;
        Assert.Contains("key for Litos is needed in the app's Settings", without);
        Assert.DoesNotContain("ask_litos", without); // never told to call a tool it doesn't have
    }

    [Fact]
    public void Tools_WithNoneOffered_TheModelIsToldNotToGuess()
    {
        var openRouter = JsonDocument.Parse(RealtimeProtocol.SessionUpdate(new RealtimeOptions())).RootElement.GetProperty("session");
        Assert.Equal("stand_by", Assert.Single(openRouter.GetProperty("tools").EnumerateArray()).GetProperty("name").GetString()); // stand-by is always there
        Assert.Contains("instead of guessing", openRouter.GetProperty("instructions").GetString());
        var gemini = JsonDocument.Parse(GeminiLiveTranslator.Setup(Gemini() with { GoogleSearch = false })).RootElement.GetProperty("setup");
        var only = Assert.Single(gemini.GetProperty("tools").EnumerateArray());
        Assert.Equal("stand_by", Assert.Single(only.GetProperty("functionDeclarations").EnumerateArray()).GetProperty("name").GetString());
    }

    /// <summary>
    /// Where facts get checked, for every combination: Google Search where the provider has it (Gemini direct) and it's
    /// on; otherwise Litos on the PC when paired (Fish and other OpenRouter models have no search); otherwise not guessing.
    /// </summary>
    [Theory]
    //          provider                     search  paired  → offers search  offers Litos  facts go to
    [InlineData(RealtimeProvider.OpenRouter, true,   true,     false,          true,         "litos")]   // Fish: no search, so Litos
    [InlineData(RealtimeProvider.OpenRouter, true,   false,    false,          false,        "nobody")]
    [InlineData(RealtimeProvider.Gemini,     true,   true,     true,           true,         "search-then-litos")]
    [InlineData(RealtimeProvider.Gemini,     false,  true,     false,          true,         "litos")]   // search switched off
    [InlineData(RealtimeProvider.Gemini,     true,   false,    true,           false,        "search")]
    [InlineData(RealtimeProvider.Gemini,     false,  false,    false,          false,        "nobody")]
    public void FactChecking_UsesSearchWhereThereIsSome_ElseLitos_ElseDoesNotGuess(
        RealtimeProvider provider, bool search, bool paired, bool offersSearch, bool offersLitos, string factsGoTo)
    {
        var options = new RealtimeOptions
        {
            Provider = provider,
            Model = provider == RealtimeProvider.Gemini ? "gemini-4-live" : RealtimeOptions.FishModel,
            GoogleSearch = search,
            AskLitos = paired,
        };
        string sent, instructions;
        if (provider == RealtimeProvider.Gemini)
        {
            sent = GeminiLiveTranslator.Setup(options);
            instructions = JsonDocument.Parse(sent).RootElement.GetProperty("setup").GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString()!;
        }
        else
        {
            sent = RealtimeProtocol.SessionUpdate(options);
            instructions = JsonDocument.Parse(sent).RootElement.GetProperty("session").GetProperty("instructions").GetString()!;
        }

        Assert.Equal(offersSearch, sent.Contains("googleSearch"));
        Assert.Equal(offersLitos, sent.Contains("\"ask_litos\""));
        switch (factsGoTo)
        {
            case "litos":
                Assert.Contains("If you aren't sure of a fact, a date or anything current, call ask_litos instead of guessing.", instructions);
                Assert.DoesNotContain("Google Search", instructions);
                break;
            case "search-then-litos":
                Assert.Contains("check with Google Search yourself before answering", instructions);
                Assert.Contains("If Google Search doesn't give a clear answer, call ask_litos instead of guessing.", instructions);
                break;
            case "search":
                Assert.Contains("check with Google Search yourself before answering", instructions);
                Assert.Contains("say you aren't sure instead of guessing", instructions);
                Assert.DoesNotContain("ask_litos", instructions);
                break;
            case "nobody":
                Assert.Contains("say so instead of guessing", instructions);
                Assert.DoesNotContain("ask_litos", instructions);
                Assert.DoesNotContain("Google Search", instructions);
                break;
        }
    }

    [Fact]
    public async Task GoogleSearchRefusedAtSetup_FactsGoToLitosInstead()
    {
        var server = new FakeServer { Gemini = true, RefuseSearch = true };
        await using var drive = new TestDrive(server, options: Gemini(), askLitos: (_, _) => Task.FromResult("July 1921, Bombay.")).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active without search");

        var setup = server.SentMessages.Last(m => m.StartsWith("{\"setup\""));
        Assert.DoesNotContain("googleSearch", setup);
        Assert.Contains("ask_litos", setup);
        Assert.Contains("call ask_litos instead of guessing", setup);

        // And the fallback works: a fact question goes to Litos and its answer back to the model.
        server.Push("""{"toolCall":{"functionCalls":[{"id":"fc1","name":"ask_litos","args":{"task":"When did Bose first meet Gandhi?"}}]}}""");
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("July 1921, Bombay.")), "Litos's answer reaches the model");
    }

    [Fact]
    public async Task Fish_HasNoSearch_SoAFactQuestionGoesToLitos()
    {
        var server = new FakeServer();
        var asked = new ConcurrentBag<string>();
        await using var drive = new TestDrive(server, askLitos: (task, _) => { asked.Add(task); return Task.FromResult("Canberra."); }).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        var update = server.SentMessages.First(m => m.Contains("\"session.update\""));
        Assert.DoesNotContain("googleSearch", update);
        Assert.Contains("ask_litos", update);

        server.Push("""{"type":"response.function_call_arguments.done","call_id":"c9","name":"ask_litos","arguments":"{\"task\":\"What is the capital of Australia?\"}"}""");
        await Wait.Until(() => asked.Contains("What is the capital of Australia?"), "Litos is asked");
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("Canberra.")), "the answer reaches Fish");
    }

    [Fact]
    public void Tools_TaskIsReadFromTheArguments()
    {
        Assert.Equal("check disk space", RealtimeTools.TaskOf("""{"task":" check disk space "}"""));
        Assert.Null(RealtimeTools.TaskOf("{}"));
        Assert.Null(RealtimeTools.TaskOf("not json"));
        Assert.Null(RealtimeTools.TaskOf(""));
    }

    [Fact]
    public void GeminiGrounding_IsReportedAsSearches()
    {
        var t = new GeminiLiveTranslator();
        var search = Assert.Single(t.Translate("""{"serverContent":{"groundingMetadata":{"webSearchQueries":["Bose Gandhi first meeting","1921 Bombay"],"searchEntryPoint":{"renderedContent":"<style/>"}}}}""").OfType<RealtimeEvent.SearchUsed>());
        Assert.Equal(["Bose Gandhi first meeting", "1921 Bombay"], search.Queries);
        Assert.Empty(t.Translate("""{"serverContent":{"groundingMetadata":{}}}""").OfType<RealtimeEvent.SearchUsed>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AskLitos_HandsTheTaskToLitos_AndSendsBackItsAnswer_OnEitherProvider(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        var asked = new ConcurrentBag<string>();
        var release = new TaskCompletionSource();
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null, askLitos: async (task, ct) =>
        {
            asked.Add(task);
            await release.Task.WaitAsync(ct);
            return "212 GB free on C:.";
        }).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        server.Push(gemini
            ? """{"toolCall":{"functionCalls":[{"id":"fc1","name":"ask_litos","args":{"task":"free space on C"}}]}}"""
            : """{"type":"response.function_call_arguments.done","call_id":"c1","name":"ask_litos","arguments":"{\"task\":\"free space on C\"}"}""");
        await Wait.Until(() => asked.Contains("free space on C"), "Litos is asked");
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("212 GB")); // not before Litos answers
        release.SetResult();
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("212 GB free on C:.")), "the answer goes back to the model");
        Assert.Equal(1, drive.Drive.Stats.LitosAsks);
    }

    [Fact]
    public async Task OpenRouter_AnAnswerThatArrivesMidReply_WaitsForAPause_ThenTheModelIsAskedToTellIt()
    {
        var server = new FakeServer();
        var release = new TaskCompletionSource();
        await using var drive = new TestDrive(server, askLitos: async (_, ct) => { await release.Task.WaitAsync(ct); return "212 GB free."; }).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        server.Push("""{"type":"response.function_call_arguments.done","call_id":"c1","name":"ask_litos","arguments":"{\"task\":\"disk\"}"}""");

        // The driver chats meanwhile; Litos answers in the middle of the model's reply.
        server.Push("""{"type":"response.created","response":{"id":"r2"}}""");
        release.SetResult();
        await Task.Delay(1500);
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("212 GB")); // not mid-reply
        server.Push("""{"type":"response.done","response":{"id":"r2","status":"completed"}}""");
        await Task.Delay(400);
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("212 GB")); // not before a second of quiet
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("212 GB")), "handed over in the pause");
        Assert.DoesNotContain("response.create", server.SentTypes);
        await Wait.Until(() => server.SentTypes.Contains("response.create"), "the model didn't carry on, so it's asked to reply");
    }

    [Fact]
    public async Task OpenRouter_AModelThatCarriesOnByItself_IsNotAskedAgain()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server, askLitos: (_, _) => Task.FromResult("done")).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        server.Push("""{"type":"response.function_call_arguments.done","call_id":"c1","name":"ask_litos","arguments":"{\"task\":\"x\"}"}""");
        await Wait.Until(() => server.SentTypes.Contains("conversation.item.create"), "result handed over");
        server.Push("""{"type":"response.created","response":{"id":"r3"}}""");
        await Task.Delay(2000);
        Assert.DoesNotContain("response.create", server.SentTypes);
    }

    [Fact]
    public async Task Gemini_TheAnswerGoesStraightOver_ScheduledForWhenIdle_EvenMidReply()
    {
        var server = new FakeServer { Gemini = true };
        var release = new TaskCompletionSource();
        await using var drive = new TestDrive(server, options: Gemini(), askLitos: async (_, ct) => { await release.Task.WaitAsync(ct); return "212 GB free."; }).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        Assert.Contains(server.SentMessages, m => m.StartsWith("{\"setup\"") && m.Contains("NON_BLOCKING"));

        server.Push("""{"toolCall":{"functionCalls":[{"id":"fc1","name":"ask_litos","args":{"task":"disk"}}]}}""");
        server.Push("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"data":"AAAA"}}]}}}"""); // chatting meanwhile
        release.SetResult();
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("212 GB")), "sent at once");
        var response = JsonDocument.Parse(server.SentMessages.Single(m => m.Contains("212 GB"))).RootElement
            .GetProperty("toolResponse").GetProperty("functionResponses")[0];
        Assert.Equal("WHEN_IDLE", response.GetProperty("scheduling").GetString());
    }

    [Fact]
    public async Task AskLitos_WhileLitosWorks_TheSessionDoesNotCloseForQuiet()
    {
        var server = new FakeServer();
        var release = new TaskCompletionSource();
        await using var drive = new TestDrive(server, idle: TimeSpan.FromMilliseconds(300), askLitos: async (_, ct) => { await release.Task.WaitAsync(ct); return "done"; }).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        server.Push("""{"type":"response.function_call_arguments.done","call_id":"c1","name":"ask_litos","arguments":"{\"task\":\"x\"}"}""");
        await Task.Delay(800);
        Assert.False(server.Closed);
        release.SetResult();
        await Wait.Until(() => server.Closed, "closes once Litos has answered and it's quiet", 3000);
    }

    [Fact]
    public async Task NotPaired_AskLitosIsNotOffered_AndACallToItIsAnsweredAnyway()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("ask_litos"));
        server.Push("""{"type":"response.function_call_arguments.done","call_id":"c1","name":"ask_litos","arguments":"{}"}""");
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("That tool")), "answered");
    }

    [Fact]
    public async Task GoogleSearchRefusedAtSetup_ConnectsAgainWithoutIt()
    {
        var server = new FakeServer { Gemini = true, RefuseSearch = true };
        await using var drive = new TestDrive(server, options: Gemini()).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active without search");
        Assert.Equal(2, server.Connects);
        Assert.DoesNotContain("googleSearch", server.SentMessages.Last(m => m.StartsWith("{\"setup\"")));
        Assert.Null(drive.Drive.LastProblem);
    }

    [Fact]
    public async Task SearchesAreCounted()
    {
        var server = new FakeServer { Gemini = true };
        await using var drive = new TestDrive(server, options: Gemini()).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        server.Push("""{"serverContent":{"groundingMetadata":{"webSearchQueries":["a","b"]}}}""");
        await Wait.Until(() => drive.Drive.Stats.Searches == 2, "two searches counted");
    }

    // ---------- the conversation record Litos gets, with or without the provider transcribing the driver ----------

    [Fact]
    public async Task Gemini_RecordsBothSides_InOrder_AndMarksACutOffReply()
    {
        var server = new FakeServer { Gemini = true };
        var ledger = new JourneyLedger("journey-1234");
        await using var drive = new TestDrive(server, options: Gemini(), ledger: ledger).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        server.Push("""{"serverContent":{"inputTranscription":{"text":"Plan a Jaipur trip."}}}""");
        server.Push("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"data":"AAAA"}}]}}}""");
        server.Push("""{"serverContent":{"outputTranscription":{"text":"Amber Fort first, then"}}}""");
        server.Push("""{"serverContent":{"interrupted":true}}""");
        server.Push("""{"serverContent":{"inputTranscription":{"text":"Add a cooking class."}}}""");
        server.Push("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"data":"AAAA"}}]}}}""");
        server.Push("""{"serverContent":{"outputTranscription":{"text":"Done."}}}""");
        server.Push("""{"serverContent":{"turnComplete":true}}""");
        await Wait.Until(() => ledger.Lines.Count == 4, "four lines");

        Assert.Equal(["user:Plan a Jaipur trip.", "assistant:Amber Fort first, then", "user:Add a cooking class.", "assistant:Done."],
            ledger.Lines.Select(l => l.Role + ":" + l.Text));
        Assert.True(ledger.Lines[1].Incomplete);
        Assert.False(ledger.Lines[3].Incomplete);
    }

    [Fact]
    public async Task OpenRouter_TranscribesTheDriversTurn_AndKeepsItBeforeTheReply()
    {
        var server = new FakeServer();
        var ledger = new JourneyLedger("journey-1234");
        var release = new TaskCompletionSource();
        byte[]? audioSent = null;
        await using var drive = new TestDrive(server, ledger: ledger, transcribe: async (pcm, ct) =>
        {
            audioSent = pcm.ToArray();
            await release.Task.WaitAsync(ct); // slower than the reply
            return "What's the capital of Australia?";
        }).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        drive.Audio.Speak(50); // 1 s
        server.Push("""{"type":"input_audio_buffer.speech_started","audio_start_ms":100}""");
        server.Push("""{"type":"input_audio_buffer.speech_stopped","audio_end_ms":900}""");
        server.Push("""{"type":"response.created","response":{"id":"r1"}}""");
        server.Push("""{"type":"response.output_audio_transcript.done","response_id":"r1","transcript":"Canberra."}""");
        server.Push("""{"type":"response.done","response":{"id":"r1","status":"completed"}}""");
        await Wait.Until(() => ledger.Lines.Count == 1, "the reply is recorded");
        Assert.Null(ledger.Pending()); // held: the driver's words aren't in yet
        release.SetResult();
        await Wait.Until(() => ledger.Lines.Count == 2, "the driver's words arrive");

        Assert.Equal(["user:What's the capital of Australia?", "assistant:Canberra."], ledger.Pending()!.Turns.Select(t => t.Role + ":" + t.Text));
        Assert.Contains("What's the capital of Australia?", drive.Heard);
        Assert.InRange(audioSent!.Length, 960 * 40, 960 * 50); // the turn's audio, ~0.8 s plus margins
    }

    [Fact]
    public async Task Gemini_IsNotTranscribedAgain()
    {
        var server = new FakeServer { Gemini = true };
        var calls = 0;
        await using var drive = new TestDrive(server, options: Gemini(), ledger: new JourneyLedger("journey-1234"),
            transcribe: (_, _) => { Interlocked.Increment(ref calls); return Task.FromResult<string?>("x"); }).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        drive.Audio.Speak(50);
        server.Push("""{"voiceActivity":{"type":"ACTIVITY_START","audioOffset":"0.100s"}}""");
        server.Push("""{"voiceActivity":{"type":"ACTIVITY_END","audioOffset":"0.900s"}}""");
        await Task.Delay(300);
        Assert.Equal(0, calls);
    }

    // ---------- reply latency, with or without the provider transcribing the driver ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplyLatency_IsFromWhenTheDriverStopped_NotFromWhenTheProviderSaidSo(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        drive.Audio.Speak(50); // 1 s of speech, recorded now
        await Task.Delay(600);   // the provider takes its time to decide the turn is over
        if (gemini)
        {
            server.Push("""{"voiceActivity":{"type":"ACTIVITY_END","audioOffset":"1.000s"}}""");
            server.Push("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"data":"AAAA"}}]}}}""");
        }
        else
        {
            server.Push("""{"type":"input_audio_buffer.speech_stopped","audio_end_ms":1000}""");
            server.Push("""{"type":"response.created","response":{"id":"r1"}}""");
            server.Push("""{"type":"response.output_audio.delta","response_id":"r1","delta":"AAAA"}""");
        }
        await Wait.Until(() => drive.Drive.Stats.LastReplyLatency is not null, "latency measured");
        Assert.True(drive.Drive.Stats.LastReplyLatency >= TimeSpan.FromMilliseconds(550), $"was {drive.Drive.Stats.LastReplyLatency}");
    }

    [Fact]
    public async Task ReplyLatency_WithoutASpeechEndPosition_CountsFromTheEvent()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        drive.Audio.Speak(50);
        await Task.Delay(400);
        server.Push("""{"type":"input_audio_buffer.speech_stopped"}""");
        server.Push("""{"type":"response.created","response":{"id":"r1"}}""");
        server.Push("""{"type":"response.output_audio.delta","response_id":"r1","delta":"AAAA"}""");
        await Wait.Until(() => drive.Drive.Stats.LastReplyLatency is not null, "latency measured");
        Assert.True(drive.Drive.Stats.LastReplyLatency < TimeSpan.FromMilliseconds(300));
    }

    // ---------- drive ----------

    [Fact]
    public async Task Wake_Connects_SendsSpeechSaidWhileConnectingFirst_AndPlaysTheReply()
    {
        var server = new FakeServer { HoldHandshake = true };
        await using var drive = new TestDrive(server).Start();

        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Audio.Started, "the microphone starts while still connecting");
        drive.Audio.Speak(3); // said before the session is ready
        await Task.Delay(50);
        Assert.Empty(server.Appends);
        server.ReleaseHandshake();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "the session is ready");
        await Wait.Until(() => server.Appends.Count >= 3, "the buffered speech is sent");

        server.Push("""{"type":"input_audio_buffer.speech_stopped","audio_end_ms":900}""");
        server.Push("""{"type":"response.created","response":{"id":"r1"}}""");
        server.Push("""{"type":"response.output_audio.delta","response_id":"r1","delta":"AAAA"}""");
        server.Push("""{"type":"response.output_audio_transcript.done","response_id":"r1","transcript":"Two plus two is four."}""");
        server.Push("""{"type":"response.done","response":{"id":"r1","status":"completed"}}""");
        await Wait.Until(() => drive.Audio.PlayedChunks == 1, "the reply plays");
        await Wait.Until(() => drive.Said.Contains("Two plus two is four."), "the reply's words arrive"); // they come after the audio
        Assert.NotNull(drive.Drive.Stats.LastReplyLatency);
        Assert.Equal(["car on", "tone Thinking"], drive.Io.Script.Skip(1).Take(2));
    }

    [Fact]
    public async Task SpeakingOverTheReply_FlushesPlayback_AndDropsTheRestOfThatReply()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        server.Push("""{"type":"response.created","response":{"id":"r1"}}""");
        server.Push("""{"type":"response.output_audio.delta","response_id":"r1","delta":"AAAA"}""");
        await Wait.Until(() => drive.Audio.PlayedChunks == 1, "the reply starts");
        server.Push("""{"type":"input_audio_buffer.speech_started","audio_start_ms":2000}""");
        await Wait.Until(() => drive.Audio.Flushes == 1, "playback is flushed");
        server.Push("""{"type":"response.output_audio.delta","response_id":"r1","delta":"AAAA"}""");
        server.Push("""{"type":"response.done","response":{"id":"r1","status":"cancelled","status_details":{"reason":"turn_detected"}}}""");
        server.Push("""{"type":"response.created","response":{"id":"r2"}}""");
        server.Push("""{"type":"response.output_audio.delta","response_id":"r2","delta":"AAAA"}""");
        await Wait.Until(() => drive.Audio.PlayedChunks == 2, "the new reply plays");
        Assert.Equal(1, drive.Drive.Stats.BargeIns);
    }

    [Fact]
    public async Task Quiet_ClosesTheSession_AndGoesBackToTheWakeWord_WithoutReconnecting()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server, idle: TimeSpan.FromMilliseconds(500),
            options: new RealtimeOptions { UsdPerHour = 1.2m, ConnectTimeout = TimeSpan.FromSeconds(5) }).Start(); // the price the API stated
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        await Wait.Until(() => server.Closed, "the idle session is closed", 3000);
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby && drive.Io.WakeWaits == 2, "back to the wake word");

        Assert.Equal(1, server.Connects);
        Assert.False(drive.Io.CarOn);
        Assert.Equal(1, drive.Drive.Stats.Sessions);
        Assert.True(drive.Drive.Stats.EstimatedUsd > 0);
        Assert.DoesNotContain("tone Sleeping", drive.Io.Script); // only when told to stand by
        await Task.Delay(300);
        Assert.Equal(1, server.Connects); // no reconnect without a wake
    }

    [Fact]
    public async Task Quiet_DoesNotCountWhileTheReplyIsStillPlaying()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server, idle: TimeSpan.FromMilliseconds(400)).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        drive.Audio.Playing = true; // a long reply still coming out of the speaker
        await Task.Delay(900);
        Assert.False(server.Closed);
        drive.Audio.Playing = false;
        await Wait.Until(() => server.Closed, "closed once it has finished playing", 3000);
    }

    [Fact]
    public async Task ARefusedKey_IsReported_AndTheDriveKeepsWaitingForTheWakeWord()
    {
        var server = new FakeServer { RefuseWith = HttpStatusCode.Unauthorized };
        await using var drive = new TestDrive(server).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.LastProblem is not null, "the problem is reported");
        await Wait.Until(() => drive.Io.WakeWaits == 2, "back to the wake word");
        Assert.Contains("401", drive.Drive.LastProblem);
        Assert.Contains("tone Unavailable", drive.Io.Script);
        Assert.False(drive.Io.CarOn);
    }

    [Fact]
    public async Task NoKey_DoesNotConnect()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server, key: null).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.LastProblem is not null, "the problem is reported");
        Assert.Equal(0, server.Connects);
    }

    [Fact]
    public async Task Button_WakesItWithoutTheWakeWord()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby, "waiting");
        drive.Drive.Press();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        Assert.DoesNotContain("wake", drive.Io.Script);
    }

    [Fact]
    public async Task APhoneCall_ClosesTheSession_AndNothingListensUntilItEnds()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        drive.Drive.CallStarted();
        await Wait.Until(() => server.Closed, "the session closes for the call");
        await Task.Delay(200);
        Assert.Equal(1, drive.Io.WakeWaits); // not listening for the wake word during the call
        Assert.False(drive.Io.CarOn);

        drive.Drive.CallEnded();
        await Wait.Until(() => drive.Io.WakeWaits == 2, "listening again after the call");
    }

    // ---------- while Litos works: a beep now and then; its time reported apart from the model's ----------

    [Fact]
    public async Task WhileLitosWorks_ABeepNowAndThen_ButNotWhileTheModelSpeaks()
    {
        var server = new FakeServer { Gemini = true };
        var release = new TaskCompletionSource();
        await using var drive = new TestDrive(server, options: Gemini(), quickTones: true,
            askLitos: async (_, ct) => { await release.Task.WaitAsync(ct); return "done"; }).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        int Beeps() => drive.Io.Script.Count(l => l == "tone StillWorking");

        server.Push("""{"toolCall":{"functionCalls":[{"id":"fc1","name":"ask_litos","args":{"task":"disk"}}]}}""");
        await Wait.Until(() => Beeps() >= 2, "beeps while Litos works and nothing is heard", 3000);

        drive.Audio.Playing = true; // the model chats meanwhile
        await Task.Delay(300);
        var whileSpeaking = Beeps();
        await Task.Delay(900);
        Assert.Equal(whileSpeaking, Beeps());

        drive.Audio.Playing = false;
        release.SetResult();
        await Wait.Until(() => server.SentKeys.Contains("toolResponse"), "the answer goes over");
        await Task.Delay(300);
        var afterAnswer = Beeps();
        await Task.Delay(900);
        Assert.Equal(afterAnswer, Beeps()); // Litos is done: no more beeps
    }

    [Fact]
    public async Task NoBeep_WhenNothingIsAskedOfLitos()
    {
        var server = new FakeServer { Gemini = true };
        await using var drive = new TestDrive(server, options: Gemini(), quickTones: true, askLitos: (_, _) => Task.FromResult("x")).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        await Task.Delay(1000);
        Assert.DoesNotContain("tone StillWorking", drive.Io.Script);
    }

    [Fact]
    public async Task AReplyThatWaitedOnLitos_IsTimedFromItsAnswer_AndLitosTimeIsReportedApart()
    {
        var server = new FakeServer { Gemini = true };
        var release = new TaskCompletionSource();
        await using var drive = new TestDrive(server, options: Gemini(), askLitos: async (_, ct) => { await release.Task.WaitAsync(ct); return "212 GB free."; }).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        drive.Audio.Speak(10);

        server.Push("""{"voiceActivity":{"type":"ACTIVITY_END","audioOffset":"0.1s"}}""");
        server.Push("""{"toolCall":{"functionCalls":[{"id":"fc1","name":"ask_litos","args":{"task":"disk"}}]}}""");
        await Task.Delay(800); // Litos works
        release.SetResult();
        await Wait.Until(() => server.SentKeys.Contains("toolResponse"), "the answer goes over");
        server.Push("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"data":"AAAA"}}]}}}""");
        await Wait.Until(() => drive.Drive.Stats.LastReplyLatency is not null, "the reply is timed");

        Assert.True(drive.Drive.Stats.LastLitosTime >= TimeSpan.FromMilliseconds(750), $"Litos took {drive.Drive.Stats.LastLitosTime}");
        Assert.True(drive.Drive.Stats.LastReplyLatency < TimeSpan.FromMilliseconds(500), $"reply {drive.Drive.Stats.LastReplyLatency}"); // the model's own time
    }

    // ---------- "stand by": closes until the wake word, by talking to it ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandBy_TheGoodbyePlaysOut_ThenTheSessionClosesUntilTheWakeWord(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        drive.Audio.Playing = true; // "Okay, call me when you need me."
        server.Push(gemini
            ? """{"toolCall":{"functionCalls":[{"id":"fc1","name":"stand_by"}]}}"""
            : """{"type":"response.function_call_arguments.done","call_id":"c1","name":"stand_by","arguments":"{}"}""");
        await Task.Delay(1000);
        Assert.False(server.Closed); // not mid-goodbye
        drive.Audio.Playing = false;
        await Wait.Until(() => server.Closed, "closes once the goodbye has played", 3000);
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby && drive.Io.WakeWaits == 2, "listening for the wake word again");
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("\"stand_by\"") && (m.Contains("toolResponse") || m.Contains("function_call_output")));
        Assert.Contains("tone Sleeping", drive.Io.Script); // audible even if the model skipped its goodbye

        drive.Io.SayWakeWord();
        await Wait.Until(() => server.Connects == 2 && drive.Drive.State == RealtimeState.Active, "wakes again");
    }

    [Fact]
    public async Task StandBy_ThenTheDriverCarriesOnTalking_StaysOn()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        server.Push("""{"type":"response.function_call_arguments.done","call_id":"c1","name":"stand_by","arguments":"{}"}""");
        server.Push("""{"type":"input_audio_buffer.speech_started","audio_start_ms":100}""");
        await Task.Delay(1200);
        Assert.False(server.Closed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandBy_WhileLitosWorks_ItsAnswerIsHeld_AndToldAtTheNextWake(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        var release = new TaskCompletionSource();
        var ledger = new JourneyLedger("j1");
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null, ledger: ledger,
            askLitos: async (_, ct) => { await release.Task.WaitAsync(ct); return "The note is mira_volcano_note.txt."; }).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        server.Push(gemini
            ? """{"toolCall":{"functionCalls":[{"id":"fc1","name":"ask_litos","args":{"task":"save a note"}},{"id":"fc2","name":"stand_by","args":{}}]}}"""
            : """{"type":"response.function_call_arguments.done","call_id":"c1","name":"ask_litos","arguments":"{\"task\":\"save a note\"}"}""");
        if (!gemini) server.Push("""{"type":"response.function_call_arguments.done","call_id":"c2","name":"stand_by","arguments":"{}"}""");
        await Wait.Until(() => server.Closed, "stands by even though Litos is still working", 3000);
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby, "standing by");

        release.SetResult(); // Litos answers while it stands by
        await Task.Delay(300);
        var sentBefore = server.SentMessages.Count;

        drive.Io.SayWakeWord();
        await Wait.Until(() => server.Connects == 2 && drive.Drive.State == RealtimeState.Active, "wakes again");
        var setup = server.SentMessages.Skip(sentBefore).First(m => m.Contains(gemini ? "\"setup\"" : "session.update"));
        Assert.Contains("mira_volcano_note.txt", setup);
        Assert.Contains("save a note", setup);
        // The driver says nothing after the wake word: the model is told to say it.
        await Wait.Until(() => server.SentMessages.Skip(sentBefore).Any(m => m.Contains("Tell the driver now")), "the model is prompted", 4000);
        if (gemini) Assert.Contains(server.SentMessages, m => m.Contains("clientContent") && m.Contains("\"turnComplete\":true"));
        else Assert.Equal("response.create", server.SentTypes.Last());

        // Told once: a later wake doesn't repeat it.
        server.Push(gemini ? """{"toolCall":{"functionCalls":[{"id":"fc3","name":"stand_by"}]}}""" : """{"type":"response.function_call_arguments.done","call_id":"c3","name":"stand_by","arguments":"{}"}""");
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby && drive.Io.WakeWaits == 3, "standing by again", 3000);
        var sentThen = server.SentMessages.Count;
        drive.Io.SayWakeWord();
        await Wait.Until(() => server.Connects == 3 && drive.Drive.State == RealtimeState.Active, "wakes a third time");
        Assert.DoesNotContain(server.SentMessages.Skip(sentThen), m => m.Contains("mira_volcano_note.txt"));
    }

    [Fact]
    public async Task HeldAnswer_WhenTheDriverSpeaksFirst_TheModelIsNotPromptedOnTop()
    {
        var server = new FakeServer { Gemini = true };
        var release = new TaskCompletionSource();
        await using var drive = new TestDrive(server, options: Gemini(), askLitos: async (_, ct) => { await release.Task.WaitAsync(ct); return "done"; }).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        server.Push("""{"toolCall":{"functionCalls":[{"id":"fc1","name":"ask_litos","args":{"task":"x"}},{"id":"fc2","name":"stand_by"}]}}""");
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby && drive.Io.WakeWaits == 2, "standing by", 3000);
        release.SetResult();
        await Task.Delay(200);

        drive.Io.SayWakeWord();
        await Wait.Until(() => server.Connects == 2 && drive.Drive.State == RealtimeState.Active, "wakes again");
        server.Push("""{"serverContent":{"inputTranscription":{"text":"what's next"}}}""");
        server.Push("""{"voiceActivity":{"type":"ACTIVITY_START"}}""");
        await Task.Delay(2000);
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("Tell the driver now"));
    }

    // ---------- the driver's own "stand by", when the model doesn't call stand_by ----------

    [Theory]
    [InlineData("Okay, standby please.")]
    [InlineData("स्टैंडबाय।")]
    [InlineData("Okay, this is enough for now. Standby.")]
    [InlineData("Okay, fine. You can go into standby.")]
    [InlineData("Stand by")]
    [InlineData("अब स्टैंड बाय करो")]
    public void AsksToStandBy_RecognisesTheDriversWords(string said) => Assert.True(RealtimeDrive.AsksToStandBy(said));

    [Theory]
    [InlineData("What does standby mean?")]
    [InlineData("Is the generator on standby at the office or did someone switch it off completely?")]
    [InlineData("Put my phone on standby mode and then tell me the weather and the traffic and the news please")]
    [InlineData("ठीक है। बढ़िया है।")]
    [InlineData("")]
    public void AsksToStandBy_LeavesOtherTalkAlone(string said) => Assert.False(RealtimeDrive.AsksToStandBy(said));

    [Fact]
    public async Task StandBy_SaidByTheDriver_ButNotCalledByTheModel_StillClosesAfterTheGoodbye()
    {
        var server = new FakeServer { Gemini = true };
        await using var drive = new TestDrive(server, options: Gemini()).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        server.Push("""{"serverContent":{"inputTranscription":{"text":"Okay, this is enough for now. Standby."}}}""");
        drive.Audio.Playing = true; // "Okay, call me when you need me." — and no stand_by call
        server.Push("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"data":"AAAA"}}]}}}""");
        server.Push("""{"serverContent":{"turnComplete":true}}""");
        await Task.Delay(1000);
        Assert.False(server.Closed); // not mid-goodbye
        drive.Audio.Playing = false;
        await Wait.Until(() => server.Closed, "closes once the goodbye has played", 3000);
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby && drive.Io.WakeWaits == 2, "listening for the wake word again");
    }

    [Fact]
    public async Task StandBy_OrdinaryTalk_DoesNotClose()
    {
        var server = new FakeServer { Gemini = true };
        await using var drive = new TestDrive(server, options: Gemini()).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        server.Push("""{"serverContent":{"inputTranscription":{"text":"What does standby mean?"}}}""");
        server.Push("""{"serverContent":{"modelTurn":{"parts":[{"inlineData":{"data":"AAAA"}}]}}}""");
        server.Push("""{"serverContent":{"turnComplete":true}}""");
        await Task.Delay(1500);
        Assert.False(server.Closed);
    }

    // ---------- notices from Litos: said in a pause, or held for the next wake ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Notice_WhileTalking_IsHandedToTheModelInAPause(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        drive.Audio.Playing = true; // mid-reply: not now
        drive.Drive.Notify("Your India Biennale photo PDF is ready.");
        await Task.Delay(1500);
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("India Biennale"));

        drive.Audio.Playing = false;
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("India Biennale") && m.Contains("Tell the driver now")), "said in the pause", 4000);
        Assert.Single(server.SentMessages, m => m.Contains("India Biennale")); // once
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Notice_WhileStandingBy_IsHeld_AndToldAtTheNextWake(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null).Start();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby, "standing by");

        drive.Drive.Notify("india_biennale_purana_qila.pdf is saved on your phone.");
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        var setup = server.SentMessages.First(m => m.Contains(gemini ? "\"setup\"" : "session.update"));
        Assert.Contains("india_biennale_purana_qila.pdf", setup);
        Assert.Contains("While you were standing by", setup);
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("Tell the driver now")), "the model is prompted", 4000);

        server.Push(gemini ? """{"toolCall":{"functionCalls":[{"id":"fc1","name":"stand_by"}]}}""" : """{"type":"response.function_call_arguments.done","call_id":"c1","name":"stand_by","arguments":"{}"}""");
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby && drive.Io.WakeWaits == 2, "standing by again", 3000);
        var sentThen = server.SentMessages.Count;
        drive.Io.SayWakeWord();
        await Wait.Until(() => server.Connects == 2 && drive.Drive.State == RealtimeState.Active, "wakes again");
        Assert.DoesNotContain(server.SentMessages.Skip(sentThen), m => m.Contains("india_biennale_purana_qila.pdf")); // told once
    }

    // ---------- waking again carries on this drive's conversation ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterAPhoneCall_TheNextSessionIsGivenTheConversation(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        var ledger = new JourneyLedger("j1");
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null, ledger: ledger).Start();
        string Setup() => server.SentMessages.Last(m => m.Contains(gemini ? "\"setup\"" : "session.update"));

        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        Assert.DoesNotContain("resuming a conversation", Setup()); // nothing said yet
        ledger.Add("user", "How many parameters did GPT-2 have?");
        ledger.Add("assistant", "Up to 1.5 billion.");
        if (gemini) server.Push("""{"serverContent":{"inputTranscription":{"text":"What about coding?"}}}"""); // the call comes before any reply
        else ledger.Add("user", "What about coding?");
        await Task.Delay(300);

        drive.Drive.CallStarted();
        await Wait.Until(() => server.Closed, "closed for the call", 3000);
        drive.Drive.CallEnded();
        await Wait.Until(() => drive.Io.WakeWaits == 2, "listening again");
        drive.Io.SayWakeWord();
        await Wait.Until(() => server.Connects == 2 && drive.Drive.State == RealtimeState.Active, "wakes again");

        Assert.Contains("resuming a conversation", Setup());
        Assert.Contains("Driver: How many parameters did GPT-2 have?", Setup());
        Assert.Contains("You: Up to 1.5 billion.", Setup());
        Assert.Contains("Driver: What about coding?", Setup());
        Assert.Contains("were not answered", Setup());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PairedMidDrive_TheNextSessionHasLitos(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null).Start();
        string Setup() => server.SentMessages.Last(m => m.Contains(gemini ? "\"setup\"" : "session.update"));
        string StandBy(int id) => gemini
            ? $$$"""{"toolCall":{"functionCalls":[{"id":"fc{{{id}}}","name":"stand_by"}]}}"""
            : $$$"""{"type":"response.function_call_arguments.done","call_id":"c{{{id}}}","name":"stand_by","arguments":"{}"}""";

        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        Assert.DoesNotContain("ask_litos", Setup()); // not paired
        server.Push(StandBy(1));
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby && drive.Io.WakeWaits == 2, "standing by", 3000);

        var asked = new TaskCompletionSource<string>();
        drive.Drive.AskLitos = (task, _) => { asked.TrySetResult(task); return Task.FromResult("The icon is on its way."); };
        drive.Io.SayWakeWord();
        await Wait.Until(() => server.Connects == 2 && drive.Drive.State == RealtimeState.Active, "wakes again");
        Assert.Contains("ask_litos", Setup());
        server.Push(gemini
            ? """{"toolCall":{"functionCalls":[{"id":"fc2","name":"ask_litos","args":{"task":"make an icon"}}]}}"""
            : """{"type":"response.function_call_arguments.done","call_id":"c2","name":"ask_litos","arguments":"{\"task\":\"make an icon\"}"}""");
        Assert.Equal("make an icon", await asked.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("The icon is on its way.")), "the answer reaches the model", 4000);
    }

    [Fact]
    public void ConversationNote_KeepsTheNewest_WithinItsLimits()
    {
        var at = DateTimeOffset.UtcNow;
        Assert.Null(RealtimeDrive.ConversationNote([], at));

        var many = Enumerable.Range(0, 100).Select(i => new VoiceTurnLine(i, i % 2 == 0 ? "user" : "assistant", $"line-{i}.", at)).ToList();
        var note = RealtimeDrive.ConversationNote(many, at.AddMinutes(12))!;
        Assert.Contains("12 minutes ago", note); Assert.Contains("Your tools may have changed", note);
        Assert.Contains("line-60.", note);
        Assert.DoesNotContain("line-59.", note);
        Assert.True(note.IndexOf("line-98.", StringComparison.Ordinal) < note.IndexOf("line-99.", StringComparison.Ordinal));
        Assert.DoesNotContain("were not answered", note); // the assistant spoke last

        var big = Enumerable.Range(0, 40).Select(i => new VoiceTurnLine(i, "user", new string('x', 5000), at)).ToList();
        Assert.InRange(RealtimeDrive.ConversationNote(big, at)!.Length, 1500, RealtimeDrive.MaxRecapChars + 1000);
    }

    // ---------- what Litos remembers about the driver goes in the live model's instructions ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DriverProfile_GoesInTheInstructions_OnceItHasArrived(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        string? profile = null;
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null, profile: () => profile).Start();
        string Setup() => server.SentMessages.Last(m => m.Contains(gemini ? "\"setup\"" : "session.update"));

        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        Assert.DoesNotContain("What Litos remembers", Setup()); // not arrived yet
        server.Push(gemini ? """{"toolCall":{"functionCalls":[{"id":"fc1","name":"stand_by"}]}}""" : """{"type":"response.function_call_arguments.done","call_id":"c1","name":"stand_by","arguments":"{}"}""");
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby && drive.Io.WakeWaits == 2, "standing by", 3000);

        profile = "Name: Nitin\nDaughter: Meera, volcano project due Friday";
        drive.Io.SayWakeWord();
        await Wait.Until(() => server.Connects == 2 && drive.Drive.State == RealtimeState.Active, "wakes again");
        Assert.Contains("What Litos remembers about the driver", Setup());
        Assert.Contains("Name: Nitin; Daughter: Meera, volcano project due Friday.", Setup());
    }

    // ---------- files the driver shared ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharedFiles_AreInTheInstructionsOfEverySession(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null, sharedFiles: () => "The driver shared budget.pdf: total 45,200.").Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        Assert.Contains("budget.pdf: total 45,200", server.SentMessages.First(m => m.Contains(gemini ? "\"setup\"" : "session.update")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileReadyMidConversation_IsHandedOverInAPause_Once(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        drive.Audio.Playing = true; // mid-reply: not now
        drive.Drive.ShareFile("The driver just shared budget.pdf.");
        await Task.Delay(1500);
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("budget.pdf"));

        drive.Audio.Playing = false;
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("just shared budget.pdf")), "handed over in the pause", 4000);
        Assert.Single(server.SentMessages, m => m.Contains("budget.pdf"));
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("Litos on the PC just sent this")); // the note as it is
    }

    [Fact]
    public async Task AFileReadyWhileConnecting_IsHandedOverOnceConnected()
    {
        var server = new FakeServer { HoldHandshake = true };
        await using var drive = new TestDrive(server).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => server.Connects == 1, "connecting"); // its instructions are already made
        drive.Drive.ShareFile("The driver just shared budget.pdf.");
        server.ReleaseHandshake();
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("just shared budget.pdf")), "handed over", 6000);
    }

    [Fact]
    public async Task AFileReadyWhileStandingBy_IsLeftToTheNextSessionsInstructions()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby, "standing by");
        drive.Drive.ShareFile("The driver just shared budget.pdf.");
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");
        await Task.Delay(1500);
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("budget.pdf")); // not said twice, nor out of the blue
    }

    // ---------- fakes ----------

    // ---------- the drive-start briefing (docs/voice-drive-briefing.md §4.4) ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABriefing_WhileStandingBy_OpensAConversationWithoutTheWakeWord(bool gemini)
    {
        var server = new FakeServer { Gemini = gemini };
        await using var drive = new TestDrive(server, options: gemini ? Gemini() : null).Start();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Standby, "standing by");

        drive.Drive.Brief("The drive has just started. Ask once whether they'd like their rundown for today.\n- A reminder today at 11 am: call the bank.");
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "opened by itself"); // no wake word said
        var setup = server.SentMessages.First(m => m.Contains(gemini ? "\"setup\"" : "session.update"));
        Assert.Contains("call the bank", setup);
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("Tell the driver now")), "the model speaks first", 4000);
    }

    [Fact]
    public async Task ABriefing_WhileTalking_IsHandedOverInAPause_AsItsOwnInstructions()
    {
        var server = new FakeServer();
        await using var drive = new TestDrive(server).Start();
        drive.Io.SayWakeWord();
        await Wait.Until(() => drive.Drive.State == RealtimeState.Active, "active");

        drive.Drive.Brief("Tell the driver what's new since their last rundown today.\n- A reminder today at 5 pm: pick up the cake.");
        await Wait.Until(() => server.SentMessages.Any(m => m.Contains("pick up the cake")), "handed over", 4000);
        Assert.DoesNotContain(server.SentMessages, m => m.Contains("pick up the cake") && m.Contains("Litos on the PC")); // not dressed as a message from Litos
        Assert.Single(server.SentMessages, m => m.Contains("pick up the cake"));
    }

    sealed class TestDrive : IAsyncDisposable
    {
        readonly CancellationTokenSource _stop = new();
        Task _run = Task.CompletedTask;

        public TestDrive(FakeServer server, TimeSpan? idle = null, string? key = "sk-test", RealtimeOptions? options = null,
            Func<RealtimeProvider, string?>? keyFor = null, Func<string, CancellationToken, Task<string>>? askLitos = null,
            JourneyLedger? ledger = null, Func<ReadOnlyMemory<byte>, CancellationToken, Task<string?>>? transcribe = null, bool quickTones = false,
            Func<string?>? profile = null, Func<string?>? sharedFiles = null, Func<IReadOnlyList<LocalTool>>? localTools = null,
            Func<string?>? listening = null, Func<(TimeSpan Quiet, TimeSpan NothingSaid)?>? quiet = null)
        {
            options ??= new RealtimeOptions { IdleTimeout = idle ?? TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromSeconds(5) };
            if (idle is { } i) options = options with { IdleTimeout = i };
            Drive = new RealtimeDrive(Io, () => Audio, o => RealtimeSessionBase.Create(o, server, _ => { }),
                (provider, _) => Task.FromResult(keyFor is null ? key : keyFor(provider)), () => options, _ => { })
            {
                AskLitos = askLitos,
                Ledger = ledger,
                TranscribeCaller = transcribe,
                WorkingToneAfter = quickTones ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(2),
                WorkingToneEvery = quickTones ? TimeSpan.FromMilliseconds(350) : TimeSpan.FromSeconds(5),
                DriverProfile = profile,
                SharedFiles = sharedFiles,
                LocalTools = localTools,
                Listening = listening,
                ListeningQuiet = quiet,
            };
            Drive.Said += Said.Add;
            Drive.Heard += Heard.Add;
        }

        public FakeVoiceIo Io { get; } = new();
        public FakeAudio Audio { get; } = new();
        public RealtimeDrive Drive { get; }
        public ConcurrentBag<string> Said { get; } = new();
        public ConcurrentBag<string> Heard { get; } = new();

        public TestDrive Start()
        {
            _run = Task.Run(() => Drive.RunAsync(_stop.Token));
            return this;
        }

        public async ValueTask DisposeAsync()
        {
            if (_stop.IsCancellationRequested) return;
            await _stop.CancelAsync();
            await _run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    sealed class FakeAudio : IRealtimeAudio
    {
        Action<ReadOnlyMemory<byte>>? _onFrame;
        public bool Started => _onFrame is not null;
        public volatile bool Playing;
        public int PlayedChunks, Flushes;

        public void Start(Action<ReadOnlyMemory<byte>> onFrame) => _onFrame = onFrame;
        public void Speak(int frames)
        {
            for (var i = 0; i < frames; i++) _onFrame!(new byte[960]);
        }
        public void Play(ReadOnlyMemory<byte> pcm) => Interlocked.Increment(ref PlayedChunks);
        public void Flush() => Interlocked.Increment(ref Flushes);
        public bool IsPlaying => Playing;
        public void Dispose() => _onFrame = null;
    }

    /// <summary>
    /// A scripted realtime endpoint: OpenRouter's events, or Gemini Live's when <see cref="Gemini"/> is set. A drive may
    /// connect to it more than once; each connect starts afresh.
    /// </summary>
    sealed class FakeServer : IRealtimeTransport
    {
        Channel<string?> _toClient = Channel.CreateUnbounded<string?>();
        readonly ConcurrentQueue<string> _sent = new();
        readonly TaskCompletionSource _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool RefuseUpdate, HoldHandshake, Gemini, RefuseSearch;
        public HttpStatusCode? RefuseWith;
        public IReadOnlyDictionary<string, string> Headers = new Dictionary<string, string>();
        public Uri? Url;
        public int Connects;
        public volatile bool Closed;

        public List<string> SentMessages => [.. _sent];
        public List<string> SentTypes => _sent.Select(m => JsonDocument.Parse(m).RootElement.GetProperty("type").GetString()!).ToList();
        public List<string> Appends => SentTypes.Where(t => t == "input_audio_buffer.append").ToList();
        /// <summary>Gemini messages have no type: the first property names them (setup, realtimeInput, toolResponse).</summary>
        public List<string> SentKeys => _sent.Select(m => JsonDocument.Parse(m).RootElement.EnumerateObject().First().Name).ToList();
        public string? CloseReason => "1000 client_closed";

        public void Push(string json) => _toClient.Writer.TryWrite(json);
        public void ReleaseHandshake() => _handshake.TrySetResult();

        public async Task ConnectAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            if (RefuseWith is { } status) throw new RealtimeConnectException(status, $"The server refused the connection: HTTP {(int)status} {status}.");
            Interlocked.Increment(ref Connects);
            Url = url;
            Headers = headers;
            Closed = false;
            _toClient = Channel.CreateUnbounded<string?>();
            if (HoldHandshake) await _handshake.Task.WaitAsync(ct);
            if (!Gemini) Push("""{"type":"session.created","session":{}}""");
        }

        public Task SendAsync(string message, CancellationToken ct)
        {
            _sent.Enqueue(message);
            if (Gemini && message.StartsWith("{\"setup\""))
                Push(RefuseUpdate || (RefuseSearch && message.Contains("googleSearch")) ? """{"error":{"status":"NOT_FOUND","message":"model not found"}}""" : """{"setupComplete":{}}""");
            if (message.Contains("\"session.update\""))
                Push(RefuseUpdate
                    ? """{"type":"error","error":{"code":"unsupported_option","message":"not supported"}}"""
                    : """{"type":"session.updated","session":{}}""");
            return Task.CompletedTask;
        }

        public async Task<string?> ReceiveAsync(CancellationToken ct) => await _toClient.Reader.ReadAsync(ct);

        public Task CloseAsync(CancellationToken ct)
        {
            Closed = true;
            _toClient.Writer.TryWrite(null);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
