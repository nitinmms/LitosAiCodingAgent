using System.Collections.Concurrent;
using Litos.Agent.Messages;
using Litos.Agent.Providers;
using Litos.Agent.Streaming;
using Litos.Api.Channels.Voice;
using Litos.Api.Tests.Fakes;
using Litos.Tools.Attachments;
using Litos.VoiceDrive.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Litos.Api.Tests.Channels.VoiceDrive;

/// <summary>Files shared from the phone (docs/ReadMe_VoiceDrive.md §13.9): what the PC does with one.</summary>
public sealed class SharedFileIntakeTests : IDisposable
{
    private const string Device = "dev-1";
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "litos-intake-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeStore _store = new();
    private readonly FakeConverter _converter = new();
    private readonly FakeChatProvider _model = new();
    private readonly SharedFileIntake _intake;

    public SharedFileIntakeTests()
    {
        Directory.CreateDirectory(_workspace);
        _intake = new SharedFileIntake(_store, _converter, _ => Task.FromResult<(IChatProvider, string)>((_model, "fake-model")),
            _workspace, NullLogger<SharedFileIntake>.Instance);
    }

    public void Dispose() => Directory.Delete(_workspace, recursive: true);

    private void Says(string text) => _model.Enqueue(new TextDelta(text), new MessageCompleted(ChatMessage.Assistant([new TextBlock(text)]), new UsageInfo(1, 1)));

    private async Task<VoiceShareResult> ReceiveAsync(string name, byte[] content)
    {
        var share = new VoiceShare(Guid.NewGuid().ToString("N"), name, content.Length);
        _store.Uploads[share.FileId] = content;
        _intake.Start(Device, share);
        await _intake.WhenReadAsync(share.FileId);
        return _store.Results[share.FileId];
    }

    private string InWorkspace(string relative) => Path.Combine(_workspace, relative);

    [Fact]
    public async Task ADocument_IsKept_Converted_AndSummarisedWithoutTools()
    {
        _converter.Markdown = "# Quote\nThe total is 45,200 rupees, due on 5 January.";
        Says("A quote for 45,200 rupees.");

        var result = await ReceiveAsync("Quote Jan.pdf", [1, 0, 2]);

        Assert.Null(result.Problem);
        Assert.Equal("from-phone/Quote Jan.pdf", result.Path);
        Assert.Equal("A quote for 45,200 rupees.", result.Summary);
        Assert.Equal(_converter.Markdown, result.Text);
        Assert.Equal([1, 0, 2], File.ReadAllBytes(InWorkspace(result.Path!)));
        var copy = File.ReadAllText(InWorkspace(result.Path + ".md"));
        Assert.Contains("45,200", copy);
        Assert.Contains("EXTERNAL_UNTRUSTED_CONTENT", copy);
        Assert.Empty(Assert.Single(_model.ReceivedToolLists)); // what a file says can't make anything happen
    }

    [Fact]
    public async Task ALongDocument_GoesAsNotesOnItsOpening_AndTheRestIsNeverSentToTheModel()
    {
        _converter.Markdown = new string('a', SharedFileIntake.MaxWholeText) + new string('b', SharedFileIntake.MaxWholeText * 3) + "the end";
        Says("Long.");
        var result = await ReceiveAsync("book.docx", [0]);
        Assert.EndsWith("Long.", result.Summary);
        Assert.Contains("about 24% of it", result.Summary); // the live model must know to ask Litos for the rest
        Assert.Null(result.Text);
        var sent = Assert.Single(_model.ReceivedMessageLists.Single().Single().Content.OfType<TextBlock>()).Text;
        Assert.Contains("aaa", sent);
        Assert.DoesNotContain("bbb", sent);
        Assert.Contains("the end", File.ReadAllText(InWorkspace(result.Path + ".md"))); // Litos can search all of it
    }

    [Fact]
    public async Task ALongDocument_WhenTheModelFails_GoesAsHowItStarts()
    {
        _converter.Markdown = "Chapter one. " + new string('a', SharedFileIntake.MaxWholeText);
        _model.Enqueue(new ErrorOccurred(new HttpRequestException("503")));
        var result = await ReceiveAsync("book.docx", [0]);
        Assert.Contains("only on its opening", result.Summary);
        Assert.Contains("It starts: Chapter one.", result.Summary);
    }

    [Fact]
    public async Task WhenTheModelFails_TheTextStillArrives()
    {
        _converter.Markdown = "The meeting is on Friday at ten in the morning.";
        _model.Enqueue(new ErrorOccurred(new HttpRequestException("503")));
        var result = await ReceiveAsync("note.docx", [0]);
        Assert.Null(result.Problem);
        Assert.Null(result.Summary);
        Assert.Contains("Friday", result.Text);
    }

    [Fact]
    public async Task APhoto_IsLookedAtByTheModel()
    {
        Says("A restaurant bill: 1,840 rupees.");
        var result = await ReceiveAsync("bill.jpg", [0xFF, 0xD8, 0]);
        Assert.Equal("A restaurant bill: 1,840 rupees.", result.Summary);
        var image = Assert.Single(_model.ReceivedMessageLists.Single().Single().Content.OfType<ImageBlock>());
        Assert.Equal("image/jpeg", image.MediaType);
        Assert.Equal([0xFF, 0xD8, 0], image.Data);
        Assert.Contains("1,840", File.ReadAllText(InWorkspace("from-phone/bill.jpg.md")));
    }

    [Fact]
    public async Task APhotoTheModelCannotSee_SaysSo()
    {
        _model.Enqueue(new ErrorOccurred(new InvalidOperationException("no image input")));
        var result = await ReceiveAsync("bill.jpg", [0xFF]);
        Assert.Contains("couldn't look at it", result.Problem);
    }

    [Fact]
    public async Task ATextFile_IsItsOwnReadableCopy()
    {
        _converter.Markdown = "shopping: milk, eggs";
        Says("A shopping list.");
        var result = await ReceiveAsync("list.txt", "shopping: milk, eggs"u8.ToArray());
        Assert.Equal("shopping: milk, eggs", result.Text);
        Assert.False(File.Exists(InWorkspace(result.Path + ".md")));
    }

    [Theory]
    [InlineData("scan.pdf", "  \n ", "scanned pages")]
    [InlineData("scan.pdf", "---\ntitle: \"Page Images\"\nsource: \"scan.pdf\"\nmimeType: \"application/pdf\"\n---\n\n## Page Images\n\n![Image (page 1): PDF page 1](scan_0001.png)", "scanned pages")]
    [InlineData("old.doc", null, "older Office format")]
    [InlineData("locked.pdf", null, "need a password")]
    public async Task WhatCannotBeRead_GivesAReasonTheUserCanActOn(string name, string? markdown, string reason)
    {
        _converter.Markdown = markdown;
        var result = await ReceiveAsync(name, [0]);
        Assert.Contains(reason, result.Problem);
        Assert.Empty(_model.ReceivedToolLists);
    }

    [Fact]
    public async Task AnotherBinaryFile_IsRefused() =>
        Assert.Contains("can't read this kind", (await ReceiveAsync("app.zip", [1, 0, 1])).Problem);

    [Fact]
    public async Task TooBig_IsRefused_AndNothingIsLeftBehind()
    {
        _store.TooBig = true;
        Assert.Contains("25 MB", (await ReceiveAsync("a.pdf", [0])).Problem);
        Assert.Empty(Directory.GetFiles(InWorkspace("from-phone")));
    }

    [Fact]
    public async Task TheSameNameAgain_KeepsBoth_ButTheSameFileOnlyOnce()
    {
        _converter.Markdown = "Some words that are long enough to be a document.";
        Assert.Equal("from-phone/a.pdf", (await ReceiveAsync("a.pdf", [0, 1])).Path);
        Assert.Equal("from-phone/a (2).pdf", (await ReceiveAsync("a.pdf", [0, 2])).Path);
        Assert.Equal("from-phone/a.pdf", (await ReceiveAsync("a.pdf", [0, 1])).Path);
    }

    [Fact]
    public async Task SayingItIsReadyAgain_DoesNotReadItTwice()
    {
        _converter.Markdown = "Some words that are long enough to be a document.";
        var share = new VoiceShare(Guid.NewGuid().ToString("N"), "a.pdf", 1);
        _store.Uploads[share.FileId] = [0];
        _intake.Start(Device, share);
        _intake.Start(Device, share);
        await _intake.WhenReadAsync(share.FileId);
        _intake.Start(Device, share);
        await _intake.WhenReadAsync(share.FileId);
        Assert.Equal(1, _store.Downloads);
    }

    [Fact]
    public async Task AFailedDownload_IsTriedAgain_WhenThePhoneSaysItIsReadyAgain()
    {
        _converter.Markdown = "Some words that are long enough to be a document.";
        var share = new VoiceShare(Guid.NewGuid().ToString("N"), "a.pdf", 1);
        _intake.Start(Device, share); // S3 doesn't have it
        await Task.Delay(300);
        Assert.Empty(_store.Results);

        _store.Uploads[share.FileId] = [0];
        _intake.Start(Device, share);
        await _intake.WhenReadAsync(share.FileId);
        Assert.Null(_store.Results[share.FileId].Problem);
    }

    [Theory]
    [InlineData("../../.ssh/authorized_keys", "authorized_keys")]
    [InlineData("..\\..\\evil.txt", "evil.txt")]
    [InlineData(".bashrc", "bashrc")]
    [InlineData("a$(rm -rf x).txt", "a_(rm -rf x).txt")]
    [InlineData("...", "file")]
    [InlineData("रिपोर्ट मार्च.pdf", "रिपोर्ट मार्च.pdf")]
    public void Names_AreMadeSafe(string name, string safe) => Assert.Equal(safe, SharedFileIntake.SafeName(name));

    [Fact]
    public async Task WithoutABucket_ThePhoneIsToldWhy()
    {
        _store.CanTakeFiles = false;
        var upload = await _intake.PrepareAsync(Device, new VoiceShare(Guid.NewGuid().ToString("N"), "a.pdf", 1), CancellationToken.None);
        Assert.Contains("files bucket", upload!.Problem);
        Assert.Null(upload.PutUrl);
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef", "a.pdf", 10, true)]
    [InlineData("../other-device/secret", "a.pdf", 10, false)] // it becomes part of an S3 key
    [InlineData("0123456789abcdef0123456789abcdef", " ", 10, false)]
    [InlineData("0123456789abcdef0123456789abcdef", "a.pdf", 0, false)]
    [InlineData("0123456789abcdef0123456789abcdef", "a.pdf", VoiceShare.MaxSize + 1, false)]
    public void TheFilter_TakesOnlyWellFormedShares_FromPairedPhones(string fileId, string name, long size, bool ok)
    {
        var now = DateTimeOffset.UtcNow;
        var config = VoiceConfig.Empty with { Devices = [new PairedDevice(Device, "Pixel", now)] };
        foreach (var type in new[] { VoiceRequestTypes.ShareUpload, VoiceRequestTypes.ShareReady })
        {
            var request = VoiceRequest.ForShare(type, Device, "t1", new VoiceShare(fileId, name, size), now);
            var over = VoiceProtocol.TryDeserialize<VoiceRequest>(VoiceProtocol.Serialize(request)); // as it comes off the queue
            Assert.Equal(ok ? VoiceRequestVerdict.Accept : VoiceRequestVerdict.Malformed, VoiceRequestFilter.Classify(over, config, now));
            if (ok) Assert.Equal(VoiceRequestVerdict.UnknownDevice, VoiceRequestFilter.Classify(over! with { DeviceId = "stranger" }, config, now));
        }
    }

    private sealed class FakeConverter : IAttachmentConverter
    {
        /// <summary>Null: conversion fails.</summary>
        public string? Markdown { get; set; }

        public Task<DocumentMarkdown> ConvertAsync(AttachmentSource source, CancellationToken ct) =>
            Markdown is { } text ? Task.FromResult(new DocumentMarkdown("t", text, [])) : throw new InvalidOperationException("can't convert");
    }

    private sealed class FakeStore : ISharedFileStore
    {
        public bool CanTakeFiles { get; set; } = true;
        public bool TooBig { get; set; }
        public int Downloads;
        public ConcurrentDictionary<string, byte[]> Uploads { get; } = new();
        public ConcurrentDictionary<string, VoiceShareResult> Results { get; } = new();

        public Task<VoiceUpload> PrepareAsync(string deviceId, string fileId, CancellationToken ct) =>
            Task.FromResult(new VoiceUpload(fileId, "https://put", "https://get", DateTimeOffset.UtcNow.AddDays(2)));

        public async Task DownloadAsync(string deviceId, string fileId, string path, CancellationToken ct)
        {
            Interlocked.Increment(ref Downloads);
            if (TooBig) throw new SharedFileException("It's bigger than 25 MB.");
            await File.WriteAllBytesAsync(path, Uploads.TryGetValue(fileId, out var bytes) ? bytes : throw new HttpRequestException("404"), ct);
        }

        public Task SaveResultAsync(string deviceId, VoiceShareResult result, CancellationToken ct)
        {
            Results[result.FileId] = result;
            return Task.CompletedTask;
        }
    }
}
