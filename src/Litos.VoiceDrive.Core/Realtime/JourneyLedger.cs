using Litos.VoiceDrive.Contracts;

namespace Litos.VoiceDrive.Core.Realtime;

/// <summary>
/// The live conversation of one journey (one drive), in order, as it goes to Litos: what the driver said and what the
/// assistant said, each with a stable sequence number, so the PC can save it idempotently (docs/ReadMe_VoiceDrive_S2S.md
/// §8.1) and put it in front of every ask. Lines not yet acknowledged by the PC are resent until they are.
///
/// A driver line can be reserved before its words are known (they're being transcribed); lines after it wait for it,
/// so the PC, which only appends, gets them in order. A reservation that never fills is dropped after
/// <see cref="FillTimeout"/>.
/// </summary>
public sealed class JourneyLedger(string journeyId, TimeProvider? clock = null)
{
    sealed class Line(int seq, string role, DateTimeOffset at, long reservedAt)
    {
        public int Seq { get; } = seq;
        public string Role { get; } = role;
        public DateTimeOffset At { get; } = at;
        public long ReservedAt { get; } = reservedAt;
        public string? Text { get; set; }
        public bool Incomplete { get; set; }
        public bool Dropped { get; set; }
    }

    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    readonly List<Line> _lines = [];
    readonly object _gate = new();
    int _nextSeq;
    int _ackedThrough = -1;
    int _version;

    public static readonly TimeSpan FillTimeout = TimeSpan.FromSeconds(30);

    public string JourneyId { get; } = journeyId;

    /// <summary>Records something said; returns its sequence number. Blank text is ignored (-1).</summary>
    public int Add(string role, string text, bool incomplete = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return -1;
        lock (_gate)
        {
            var line = new Line(_nextSeq++, role, _clock.GetUtcNow(), _clock.GetTimestamp()) { Text = text.Trim(), Incomplete = incomplete };
            _lines.Add(line);
            return line.Seq;
        }
    }

    /// <summary>Holds a place for a line whose words come later (<see cref="Fill"/>), keeping the order of the conversation.</summary>
    public int Reserve(string role)
    {
        lock (_gate)
        {
            var line = new Line(_nextSeq++, role, _clock.GetUtcNow(), _clock.GetTimestamp());
            _lines.Add(line);
            return line.Seq;
        }
    }

    /// <summary>The words for a reserved line; null or blank drops it (nothing was understood).</summary>
    public void Fill(int seq, string? text)
    {
        lock (_gate)
        {
            if (_lines.FirstOrDefault(l => l.Seq == seq) is not { } line || line.Text is not null) return;
            if (string.IsNullOrWhiteSpace(text)) line.Dropped = true;
            else line.Text = text.Trim();
        }
    }

    /// <summary>Every line with words so far, in order (for the screen and tests).</summary>
    public IReadOnlyList<VoiceTurnLine> Lines
    {
        get
        {
            lock (_gate) return [.. _lines.Where(l => l.Text is not null).Select(ToTurn)];
        }
    }

    /// <summary>
    /// The lines the PC hasn't acknowledged, as the next checkpoint, or null if there are none ready. Stops before a
    /// reserved line still waiting for its words, so nothing reaches the PC out of order.
    /// </summary>
    public VoiceCheckpoint? Pending()
    {
        lock (_gate)
        {
            var ready = new List<VoiceTurnLine>();
            foreach (var line in _lines.Where(l => l.Seq > _ackedThrough))
            {
                if (line.Dropped) continue;
                if (line.Text is null)
                {
                    if (_clock.GetElapsedTime(line.ReservedAt) < FillTimeout) break;
                    line.Dropped = true; // never understood: skip it rather than hold everything up
                    continue;
                }
                ready.Add(ToTurn(line));
                if (ready.Count == VoiceCheckpoint.MaxTurns) break;
            }
            return ready.Count == 0 ? null : new VoiceCheckpoint(JourneyId, ++_version, ready);
        }
    }

    /// <summary>The PC has saved everything up to and including <paramref name="throughSeq"/>.</summary>
    public void Acked(int throughSeq)
    {
        lock (_gate) _ackedThrough = Math.Max(_ackedThrough, throughSeq);
    }

    public bool HasUnsent
    {
        get
        {
            lock (_gate) return _lines.Any(l => l.Seq > _ackedThrough && !l.Dropped);
        }
    }

    static VoiceTurnLine ToTurn(Line line) => new(line.Seq, line.Role, line.Text!, line.At, line.Incomplete);
}
