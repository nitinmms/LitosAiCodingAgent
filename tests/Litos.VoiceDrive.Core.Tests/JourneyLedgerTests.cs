using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Core.Tests;

public sealed class JourneyLedgerTests
{
    [Fact]
    public void Lines_KeepTheirOrder_AndSequence()
    {
        var ledger = new JourneyLedger("journey-1234");
        Assert.Equal(0, ledger.Add("user", " Hi "));
        Assert.Equal(-1, ledger.Add("assistant", "  ")); // blank: ignored
        Assert.Equal(1, ledger.Add("assistant", "Hello!", incomplete: true));
        var pending = ledger.Pending()!;
        Assert.Equal([0, 1], pending.Turns.Select(t => t.Seq));
        Assert.Equal("Hi", pending.Turns[0].Text);
        Assert.True(pending.Turns[1].Incomplete);
    }

    [Fact]
    public void AReservedLine_HoldsBackWhatFollows_UntilItsWordsArrive()
    {
        var ledger = new JourneyLedger("journey-1234");
        var driver = ledger.Reserve("user");      // being transcribed
        ledger.Add("assistant", "Canberra.");     // the reply came first
        Assert.Null(ledger.Pending());             // nothing out of order
        ledger.Fill(driver, "Capital of Australia?");
        Assert.Equal(["Capital of Australia?", "Canberra."], ledger.Pending()!.Turns.Select(t => t.Text));
    }

    [Fact]
    public void AReservationThatNeverFills_IsDroppedAfterAWhile()
    {
        var clock = new SteppingClock();
        var ledger = new JourneyLedger("journey-1234", clock);
        ledger.Reserve("user");
        ledger.Add("assistant", "Sorry, I didn't catch that.");
        Assert.Null(ledger.Pending());
        clock.Advance(JourneyLedger.FillTimeout + TimeSpan.FromSeconds(1));
        Assert.Equal(["Sorry, I didn't catch that."], ledger.Pending()!.Turns.Select(t => t.Text));
    }

    [Fact]
    public void AnEmptyTranscript_DropsTheReservation()
    {
        var ledger = new JourneyLedger("journey-1234");
        var seq = ledger.Reserve("user");
        ledger.Add("assistant", "Yes?");
        ledger.Fill(seq, " ");
        Assert.Equal(["Yes?"], ledger.Pending()!.Turns.Select(t => t.Text));
    }

    [Fact]
    public void Acked_LinesAreNotSentAgain_AndVersionsGoUp()
    {
        var ledger = new JourneyLedger("journey-1234");
        ledger.Add("user", "a");
        var first = ledger.Pending()!;
        ledger.Acked(first.Turns[^1].Seq);
        Assert.Null(ledger.Pending());
        ledger.Add("assistant", "b");
        var second = ledger.Pending()!;
        Assert.Equal(["b"], second.Turns.Select(t => t.Text));
        Assert.True(second.Version > first.Version);
    }

    /// <summary>A clock that moves only when told to.</summary>
    sealed class SteppingClock : TimeProvider
    {
        long _ticks;
        public void Advance(TimeSpan by) => _ticks += (long)(by.TotalSeconds * TimestampFrequency);
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => 1_000_000;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero).AddSeconds((double)_ticks / TimestampFrequency);
    }
}
