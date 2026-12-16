using Litos.VoiceDrive.Contracts;
using System.Diagnostics;
using System.Threading.Channels;
using Amazon.Runtime;
using Litos.VoiceDrive.Core.Drive;
using Litos.VoiceDrive.Core.Link;

/// <summary>
/// <c>--drive</c>: runs the phone app's real conversation flow (Litos.VoiceDrive.Core's DriveSession) against the
/// real queues and PC, with the console standing in for the audio. A line starting "hey jarvis" is the wake word
/// (anything after it is the question said in the same breath); other lines are what the phone hears when it
/// listens; an empty line is silence. Spoken lines, tones and car-audio switches are printed with timings.
/// End of input ends the drive, so a scripted run is: printf 'hey jarvis what is 2+2\n\n' | litos-voice --drive ...
/// </summary>
static class DriveMode
{
    public static async Task<int> RunAsync(string profile, PhonePairing pairing, AWSCredentials credentials)
    {
        using var stop = new CancellationTokenSource();
        var io = new ConsoleVoiceIo(stop);
        using var queue = new SqsPhoneQueue(pairing, credentials);
        // Files Litos sends (send_to_phone) are downloaded to a temp folder, as the phone would into Download/Litos.
        var downloads = new List<Task>();
        DriveSession? current = null;
        void OnFile(VoiceFile file) => downloads.Add(Task.Run(async () =>
        {
            var folder = Path.Combine(Path.GetTempPath(), "litos-voice-files", file.FileId);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, Path.GetFileName(file.Name));
            using var http = new HttpClient();
            await File.WriteAllBytesAsync(path, await http.GetByteArrayAsync(file.Url));
            io.Print($"FILE saved: {path} ({new FileInfo(path).Length:N0} bytes)");
            current?.Announce(SpokenLines.FileSaved(file.Name));
        }));
        var session = new DriveSession(queue, io, new DriveSettings(), pairing.DeviceId, m => io.Print($"(log) {m}"), OnFile);
        current = session;
        session.Changed += e =>
        {
            if (e.Kind == DriveEventKind.State) io.Print($"[{e.State}]");
            else if (e.Kind is DriveEventKind.PcOnline) io.Print($"[PC online, ping {e.Latency?.TotalMilliseconds:0} ms]");
            else if (e.Kind is DriveEventKind.PcOffline) io.Print("[PC offline]");
        };
        io.Print($"Drive {session.SessionId} as {pairing.DeviceId} with profile {profile}. Say \"hey jarvis …\".");
        await session.RunAsync(stop.Token);
        await Task.WhenAll(downloads);
        return 0;
    }

    sealed class ConsoleVoiceIo : IVoiceIo
    {
        readonly Stopwatch _clock = Stopwatch.StartNew();
        readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
        readonly CancellationTokenSource _endOfInput;
        string? _sameBreath;

        public ConsoleVoiceIo(CancellationTokenSource endOfInput)
        {
            _endOfInput = endOfInput;
            new Thread(() =>
            {
                while (Console.ReadLine() is { } line) _lines.Writer.TryWrite(line);
                _lines.Writer.TryComplete();
            }) { IsBackground = true }.Start();
        }

        public void Print(string text) => Console.WriteLine($"{_clock.Elapsed.TotalSeconds,7:0.00}s  {text}");

        async Task<string?> NextLineAsync(CancellationToken ct)
        {
            try
            {
                return await _lines.Reader.ReadAsync(ct);
            }
            catch (ChannelClosedException)
            {
                // Out of script: let the current exchange finish, then end the drive.
                _ = Task.Delay(TimeSpan.FromSeconds(1)).ContinueWith(_ => _endOfInput.Cancel());
                await Task.Delay(Timeout.Infinite, ct);
                return null;
            }
        }

        public async Task WaitForWakeWordAsync(CancellationToken ct)
        {
            while (true)
            {
                var line = await NextLineAsync(ct);
                if (line is null) continue;
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("hey jarvis", StringComparison.OrdinalIgnoreCase)) continue;
                _sameBreath = trimmed["hey jarvis".Length..].Trim(' ', ',', '.');
                Print("(wake word)");
                return;
            }
        }

        public async Task<string?> ListenAsync(ListenFrom from, TimeSpan startTimeout, CancellationToken ct)
        {
            string? heard;
            if (_sameBreath is not null)
            {
                heard = _sameBreath.Length == 0 ? null : _sameBreath;
                _sameBreath = null;
            }
            else
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(startTimeout);
                try { heard = await NextLineAsync(wait.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { heard = null; }
                if (string.IsNullOrWhiteSpace(heard)) heard = null;
            }
            Print($"(heard on {from}) {heard ?? "(silence)"}");
            return heard;
        }

        public async Task SpeakAsync(string text, CancellationToken ct)
        {
            Print($"SPEAK: {text}");
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(60 * text.Split(' ').Length, 2000)), ct);
        }

        public Task UseCarAudioAsync(CancellationToken ct)
        {
            Print("(car audio on)");
            return Task.CompletedTask;
        }

        public void ReleaseCarAudio() => Print("(car audio off)");

        public void PlayTone(DriveTone tone) => Print($"(tone: {tone})");
    }
}
