using Litos.Api.Channels.Telegram;
using Litos.VoiceDrive.Contracts;
using Microsoft.Extensions.Logging;

namespace Litos.Api.Channels.Voice;

/// <summary>What the Voice page shows after creating a pairing code.</summary>
public sealed record VoicePairing(PairedDevice Device, string PayloadJson, byte[] QrPng);

/// <summary>
/// The voice channel's receive loop (docs/ReadMe_VoiceDrive.md §7), the counterpart of
/// TelegramBridge: long-polls the requests queue, drops what must not run, and hands the rest to
/// VoiceSessionDriver. Started from VoiceSetup.razor's toggle and again at boot when it was left
/// enabled, exactly like Telegram.
///
/// Every message is deleted as soon as it is read, before it is handled. A long turn outlasts the
/// queue's 30 s visibility timeout, and a message still on the queue then would be delivered again
/// and run twice; losing a request to a crash is the better failure, since the phone notices the
/// missing ack and says so.
/// </summary>
public sealed class SqsBridge(
    IVoiceQueue queue,
    VoiceConfigStore configStore,
    VoiceSessionDriver driver,
    ILogger<SqsBridge> logger,
    Func<DateTimeOffset>? clock = null) : IChannelBridge
{
    private static readonly TimeSpan ErrorBackoff = TimeSpan.FromSeconds(5);

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private CancellationTokenSource? _receiving;

    public string ChannelName => VoiceSessionDriver.ChannelName;

    public bool IsRunning => _receiving is { IsCancellationRequested: false };

    public Task StartAsync(CancellationToken ct)
    {
        _receiving?.Cancel();
        _receiving = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _receiving.Token;
        _ = Task.Run(() => ReceiveLoopAsync(token), CancellationToken.None);
        logger.LogInformation("Voice bridge started");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        _receiving?.Cancel();
        _receiving = null;
        logger.LogInformation("Voice bridge stopped");
        return Task.CompletedTask;
    }

    /// <summary>A pairing code for a phone with a default name; the Voice page uses <see cref="CreatePairing"/> to name it and add its key.</summary>
    public Task<PairingHandle> BeginPairingAsync(CancellationToken ct)
    {
        var pairing = CreatePairing("Phone", accessKeyId: null, secretAccessKey: null);
        return Task.FromResult(new PairingHandle(pairing.Device.DeviceId, pairing.QrPng));
    }

    /// <summary>
    /// Pairs a new phone: it is allowed from now on, and the QR code carries everything the app
    /// needs. The phone's key is put into the code only, never into voice.json.
    /// </summary>
    public VoicePairing CreatePairing(string name, string? accessKeyId, string? secretAccessKey)
    {
        var config = configStore.Current;
        if (!config.QueuesConfigured)
            throw new InvalidOperationException("Set both queue URLs before pairing a phone.");

        var device = new PairedDevice(Guid.NewGuid().ToString("n"), string.IsNullOrWhiteSpace(name) ? "Phone" : name.Trim(), _clock());
        configStore.Update(cfg => cfg with { Devices = [.. cfg.Devices, device] });

        var payload = new VoicePairingPayload(
            VoiceProtocol.Version,
            config.RequestQueueUrl!,
            config.ReplyQueueUrl!,
            device.DeviceId,
            string.IsNullOrWhiteSpace(accessKeyId) ? null : accessKeyId.Trim(),
            string.IsNullOrWhiteSpace(secretAccessKey) ? null : secretAccessKey.Trim());
        var json = VoiceProtocol.Serialize(payload);
        return new VoicePairing(device, json, QrCodeGenerator.GeneratePng(json, pixelsPerModule: 6));
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!configStore.Current.QueuesConfigured)
                {
                    await Task.Delay(ErrorBackoff, ct);
                    continue;
                }

                await PollOnceAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Voice queue polling failed; retrying in {Seconds} s", ErrorBackoff.TotalSeconds);
                try { await Task.Delay(ErrorBackoff, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>One receive-and-handle pass. Internal so tests drive the loop one step at a time.</summary>
    internal async Task PollOnceAsync(CancellationToken ct)
    {
        foreach (var message in await queue.ReceiveRequestsAsync(ct))
        {
            await queue.DeleteRequestAsync(message.ReceiptHandle, ct);

            var request = VoiceProtocol.TryDeserialize<VoiceRequest>(message.Body);
            var verdict = VoiceRequestFilter.Classify(request, configStore.Current, _clock());
            if (verdict != VoiceRequestVerdict.Accept)
            {
                logger.LogWarning("Dropped voice request ({Verdict}) from device {DeviceId}", verdict, request?.DeviceId ?? "?");
                continue;
            }

            try
            {
                await driver.HandleAsync(request!, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Voice request {Type} {TurnId} failed", request!.Type, request.TurnId);
            }
        }
    }
}
