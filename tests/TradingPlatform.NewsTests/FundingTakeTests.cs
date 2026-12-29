using FluentAssertions;
using TradingPlatform.Application.Trading;
using TradingPlatform.News;
using Xunit;

namespace TradingPlatform.NewsTests;

public sealed class FundingTakeTests
{
    private static readonly DateTimeOffset FundingAt = new(2026, 12, 19, 16, 0, 0, TimeSpan.Zero);
    private static readonly FundingTakeOptions Options = new();

    [Fact]
    public void Negative_one_percent_is_a_long_a_minute_before_funding()
    {
        var decision = FundingTake.Decide("AAAUSDT", -0.012m, FundingAt, 1.25m, FundingAt.AddSeconds(-45), Options);
        decision.Signal.Should().Be(FundingTakeSignals.Long);
    }

    [Fact]
    public void Positive_one_percent_is_a_short_a_minute_before_funding()
    {
        var decision = FundingTake.Decide("BBBUSDT", 0.015m, FundingAt, 2.5m, FundingAt.AddSeconds(-30), Options);
        decision.Signal.Should().Be(FundingTakeSignals.Short);
    }

    [Fact]
    public void Funding_inside_one_percent_is_not_a_trade()
    {
        FundingTake.Decide("BTCUSDT", 0.0001m, FundingAt, 100_000m, FundingAt.AddSeconds(-30), Options)
            .Signal.Should().Be(FundingTakeSignals.NoTrade);
        FundingTake.Decide("BTCUSDT", -0.009m, FundingAt, 100_000m, FundingAt.AddSeconds(-30), Options)
            .Signal.Should().Be(FundingTakeSignals.NoTrade);
    }

    [Fact]
    public void A_coin_is_not_prepared_three_minutes_before_funding()
    {
        var decision = FundingTake.Decide("AAAUSDT", -0.02m, FundingAt, 1m, FundingAt.AddMinutes(-3), Options);
        decision.Signal.Should().Be(FundingTakeSignals.NoTrade);
        decision.Reason.Should().Contain("Waiting");
    }

    [Fact]
    public void A_coin_is_not_prepared_inside_the_last_ten_seconds()
    {
        FundingTake.Decide("AAAUSDT", 0.02m, FundingAt, 1m, FundingAt.AddSeconds(-9), Options)
            .Signal.Should().Be(FundingTakeSignals.NoTrade);
        FundingTake.Decide("AAAUSDT", 0.02m, FundingAt, 1m, FundingAt.AddSeconds(-10), Options)
            .Signal.Should().Be(FundingTakeSignals.Short);
    }

    [Fact]
    public void Binance_is_asked_only_in_the_last_minute_before_each_hour()
    {
        var hour = new DateTimeOffset(2026, 12, 19, 16, 0, 0, TimeSpan.Zero);
        FundingTake.InScanWindow(hour.AddMinutes(-30), Options).Should().BeFalse();
        FundingTake.InScanWindow(hour.AddSeconds(-76), Options).Should().BeFalse();
        FundingTake.InScanWindow(hour.AddSeconds(-75), Options).Should().BeTrue();
        FundingTake.InScanWindow(hour.AddSeconds(-30), Options).Should().BeTrue();
        FundingTake.InScanWindow(hour.AddSeconds(-10), Options).Should().BeTrue();
        FundingTake.InScanWindow(hour.AddSeconds(-9), Options).Should().BeFalse();
        FundingTake.InScanWindow(hour.AddSeconds(5), Options).Should().BeFalse();
    }

    [Fact]
    public void Entry_is_five_seconds_before_and_flip_one_second_after_settlement()
    {
        FundingTake.EntryAt(FundingAt, Options).Should().Be(FundingAt.AddSeconds(-5));
        FundingTake.LatestEntryAt(FundingAt, Options).Should().Be(FundingAt.AddSeconds(-2));
        FundingTake.FlipAt(FundingAt, Options).Should().Be(FundingAt.AddSeconds(1));
        FundingTake.LatestFlipAt(FundingAt, Options).Should().Be(FundingAt.AddSeconds(11));
        FundingTake.OppositeExitAt(FundingAt.AddSeconds(1.2), Options).Should().Be(FundingAt.AddSeconds(301.2));
    }

    [Fact]
    public void The_flip_never_goes_out_before_settlement()
    {
        var options = new FundingTakeOptions { FlipSecondsAfter = 0 };
        FundingTake.FlipAt(FundingAt, options).Should().BeAfter(FundingAt);
    }

    [Fact]
    public void Prepared_entry_waits_until_the_latest_entry_second_then_drops()
    {
        FundingTake.NextStep(FundingTakePhases.Armed, FundingAt, null, FundingAt.AddSeconds(-3), Options)
            .Should().Be(FundingTakeStep.WaitForEntry);
        FundingTake.NextStep(FundingTakePhases.Armed, FundingAt, null, FundingAt.AddSeconds(-1.9), Options)
            .Should().Be(FundingTakeStep.DropBeforeEntry);
    }

    [Fact]
    public void Funding_side_flips_inside_the_grace_and_closes_after_it()
    {
        FundingTake.NextStep(FundingTakePhases.Receive, FundingAt, null, FundingAt.AddSeconds(-4), Options)
            .Should().Be(FundingTakeStep.Flip);
        FundingTake.NextStep(FundingTakePhases.Receive, FundingAt, null, FundingAt.AddSeconds(11), Options)
            .Should().Be(FundingTakeStep.Flip);
        FundingTake.NextStep(FundingTakePhases.Receive, FundingAt, null, FundingAt.AddSeconds(12), Options)
            .Should().Be(FundingTakeStep.CloseReceive);
        FundingTake.NextStep(string.Empty, FundingAt, null, FundingAt.AddMinutes(5), Options)
            .Should().Be(FundingTakeStep.CloseReceive);
    }

    [Fact]
    public void Opposite_side_is_held_three_hundred_seconds_from_its_fill()
    {
        var opened = FundingAt.AddSeconds(1.3);
        FundingTake.NextStep(FundingTakePhases.Opposite, FundingAt, opened, opened.AddSeconds(299), Options)
            .Should().Be(FundingTakeStep.HoldOpposite);
        FundingTake.NextStep(FundingTakePhases.Opposite, FundingAt, opened, opened.AddSeconds(300), Options)
            .Should().Be(FundingTakeStep.CloseOpposite);
        FundingTake.NextStep(FundingTakePhases.Closed, FundingAt, opened, opened, Options)
            .Should().Be(FundingTakeStep.Done);
    }

    [Fact]
    public void Twice_the_size_closes_the_funding_side_and_opens_the_opposite()
    {
        FundingTake.AfterFlip(10m, 20m).Should().Be((0m, 10m));
        FundingTake.AfterFlip(10m, 6m).Should().Be((4m, 0m));
        FundingTake.AfterFlip(10m, 14m).Should().Be((0m, 4m));
        FundingTake.AfterFlip(10m, 0m).Should().Be((10m, 0m));
    }

    [Fact]
    public void Opposite_side_is_the_other_direction()
    {
        FundingTake.Opposite(FundingTakeSignals.Long).Should().Be(FundingTakeSignals.Short);
        FundingTake.Opposite(FundingTakeSignals.Short).Should().Be(FundingTakeSignals.Long);
    }

    [Fact]
    public void Stop_is_two_percent_and_rounded_away_from_entry()
    {
        FundingTake.StopPrice(FundingTakeSignals.Short, 1.2345m, 2m, 0.0001m).Should().Be(1.2592m);
        FundingTake.StopPrice(FundingTakeSignals.Long, 1.2345m, 2m, 0.0001m).Should().Be(1.2098m);
    }

    [Fact]
    public void A_two_percent_adverse_move_hits_the_stop()
    {
        FundingTake.StopHit(FundingTakeSignals.Long, 100m, 97.9m, 2m).Should().BeTrue();
        FundingTake.StopHit(FundingTakeSignals.Short, 100m, 102.1m, 2m).Should().BeTrue();
        FundingTake.StopHit(FundingTakeSignals.Short, 100m, 101m, 2m).Should().BeFalse();
    }

    [Fact]
    public void Funding_cash_is_positive_for_the_receiving_side()
    {
        FundingTake.FundingCash(FundingTakeSignals.Long, -0.012m, 100m, 2m).Should().Be(2.4m);
        FundingTake.FundingCash(FundingTakeSignals.Short, 0.012m, 100m, 2m).Should().Be(2.4m);
    }

    [Fact]
    public void Clock_offset_uses_the_round_trip_midpoint()
    {
        var sent = new DateTimeOffset(2026, 12, 19, 15, 59, 0, TimeSpan.Zero);
        var received = sent.AddMilliseconds(100);
        var server = sent.AddMilliseconds(50 + 700);
        FundingTake.ClockOffset(sent, received, server).Should().Be(TimeSpan.FromMilliseconds(700));
    }

    [Fact]
    public void Funding_take_client_ids_stay_out_of_the_bot_book()
    {
        var id = FundingTake.ClientOrderId("AAAUSDT", FundingAt);
        id.Should().StartWith("fund-");
        (id + FundingTake.CloseSuffix + "12").Length.Should().BeLessThanOrEqualTo(36);
        ExternalBook.IsNewsOrPump(id + FundingTake.FlipSuffix).Should().BeTrue();
        ExternalBook.BookLabel("AAAUSDT", [new ExternalBook.OutsideMark("AAAUSDT", FundingAt, false, id)]).Should().Be(ExternalBook.FundingBook);
    }
}
