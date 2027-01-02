using FluentAssertions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.Trading;
using TradingPlatform.News;
using Xunit;

namespace TradingPlatform.NewsTests;

public sealed class UnexplainedPumpShortTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly UnexplainedPumpOptions Options = new();

    [Fact]
    public void One_day_rise_above_150_with_no_catalyst_and_a_stall_is_a_short()
    {
        var move = Move(high24h: 0.060m, last: 0.050m, base24: 0.020m);
        move!.Rise.Should().BeGreaterThan(1.50m);
        var decision = Decide(move, stalled: true, PumpNewsVerdict.Clear("none"));
        decision.Signal.Should().Be(UnexplainedPumpSignals.Short);
        decision.DaySpan.Should().Be(1);
    }

    [Fact]
    public void Model_saying_the_news_caused_the_rise_blocks_the_short()
    {
        PumpRiseReview.TryParse("""{"explainsRise":true,"reason":"Binance listed IRYS today."}""", out var news).Should().BeTrue();
        news.CatalystFound.Should().BeTrue();
        Decide(Move(0.060m, 0.050m, 0.020m), true, news).Signal.Should().Be(UnexplainedPumpSignals.NoTrade);
    }

    [Fact]
    public void Model_saying_a_promo_did_not_cause_the_rise_allows_the_short()
    {
        const string json = """{"explainsRise":false,"reason":"The openPR piece names IRYS only to advertise AlphaPepe."}""";
        PumpRiseReview.TryParse(json, out var news).Should().BeTrue();
        news.CatalystFound.Should().BeFalse();
        var decision = Decide(Move(0.060m, 0.050m, 0.020m), true, news);
        decision.Signal.Should().Be(UnexplainedPumpSignals.Short);
        decision.Reason.Should().Contain("AlphaPepe");
    }

    [Fact]
    public void A_fenced_model_reply_still_parses()
    {
        const string json = """
            ```json
            {"explainsRise":false,"reason":"Price recap only."}
            ```
            """;
        PumpRiseReview.TryParse(json, out var news).Should().BeTrue();
        news.CatalystFound.Should().BeFalse();
    }

    [Fact]
    public void A_broken_model_reply_does_not_short()
    {
        PumpRiseReview.TryParse("not json", out _).Should().BeFalse();
        var decision = Decide(Move(0.060m, 0.050m, 0.020m), true, PumpNewsVerdict.Incomplete("The model reply could not be read. No short."));
        decision.Signal.Should().Be(UnexplainedPumpSignals.NoTrade);
    }

    [Fact]
    public void The_same_headlines_are_not_sent_again()
    {
        var headlines = new[] { new PumpHeadline("Irys surges", "body", "openPR.com", Start) };
        var fingerprint = PumpRiseReview.Fingerprint(headlines);
        var prior = new PumpAskRecord
        {
            Symbol = "IRYSUSDT",
            Fingerprint = fingerprint,
            AskedAt = Start,
            Succeeded = true,
            CatalystFound = false,
            Reason = "promo"
        };
        PumpRiseReview.ShouldAsk(prior, fingerprint, Start.AddMinutes(5)).Should().BeFalse();
        PumpRiseReview.ShouldAsk(prior, fingerprint, Start.AddDays(2)).Should().BeFalse();
        PumpRiseReview.ShouldAsk(null, fingerprint, Start).Should().BeTrue();
    }

    [Fact]
    public void A_new_headline_is_sent_once()
    {
        var first = PumpRiseReview.Fingerprint([new PumpHeadline("Irys surges", "a", "openPR.com", Start)]);
        var second = PumpRiseReview.Fingerprint(
        [
            new PumpHeadline("Irys surges", "a", "openPR.com", Start),
            new PumpHeadline("Binance lists IRYS", "listing", "binance", Start)
        ]);
        var prior = new PumpAskRecord { Fingerprint = first, AskedAt = Start, Succeeded = true };
        PumpRiseReview.ShouldAsk(prior, second, Start.AddMinutes(1)).Should().BeTrue();
    }

    [Fact]
    public void A_failed_call_waits_before_trying_again()
    {
        var prior = new PumpAskRecord { Fingerprint = "abc", AskedAt = Start, Succeeded = false, Reason = "timeout" };
        PumpRiseReview.ShouldAsk(prior, "abc", Start.AddMinutes(10)).Should().BeFalse();
        PumpRiseReview.ShouldAsk(prior, "abc", Start.AddMinutes(30)).Should().BeTrue();
    }

    [Fact]
    public void Fingerprint_ignores_order_and_body()
    {
        var a = PumpRiseReview.Fingerprint(
        [
            new PumpHeadline("B", "one", "s", Start),
            new PumpHeadline("A", "two", "s", Start)
        ]);
        var b = PumpRiseReview.Fingerprint(
        [
            new PumpHeadline("A", "changed", "s", Start.AddHours(1)),
            new PumpHeadline("B", "other", "s", Start)
        ]);
        a.Should().Be(b);
    }

    [Fact]
    public void For_model_keeps_the_coin_and_drops_other_listings()
    {
        var rows = PumpRiseReview.ForModel(
            [
                new PumpHeadline("Binance will list FOO", "FOO", "binance", Start),
                new PumpHeadline("Best Crypto: Irys Surges as AlphaPepe Unlocks", "pre-listing", "google-news", Start),
                new PumpHeadline("Datachain rally", "storage", "google-news", Start)
            ],
            "IRYS",
            "IRYSUSDT");
        rows.Select(row => row.Title).Should().Equal(
            "Best Crypto: Irys Surges as AlphaPepe Unlocks",
            "Datachain rally");
    }

    [Fact]
    public void Prompt_sends_every_selected_headline_together()
    {
        var (system, user) = PumpRiseReview.Prompt(
            "IRYSUSDT",
            "IRYS",
            3.65m,
            [
                new PumpHeadline("Irys surges", "AlphaPepe", "openPR.com", Start),
                new PumpHeadline("IRYS volume", "no announcement", "google-news", Start)
            ]);
        system.Should().Contain("explainsRise");
        user.Should().Contain("IRYSUSDT");
        user.Should().Contain("Irys surges");
        user.Should().Contain("IRYS volume");
        user.Should().Contain("365%");
        user.Should().Contain("24 hours");
    }

    [Fact]
    public void A_wide_pump_stop_is_capped_so_nine_times_leverage_can_enter()
    {
        UnexplainedPumpShort.StopPercent(1.2818m, 1.43m, 0.50m).Should().Be(67.34m);
        UnexplainedPumpShort.OrderStopPercent(1.2818m, 1.43m, 0.50m).Should().Be(6.5m);
        UnexplainedPumpShort.OrderLeverage.Should().Be(9m);
        UnexplainedPumpShort.DisasterStopPrice(0.0100m).Should().Be(0.01065m);
    }

    [Theory]
    [InlineData(310, 31.00)]
    [InlineData(777, 77.70)]
    [InlineData(5000, 500)]
    [InlineData(8000, 500)]
    public void Entry_margin_is_ten_percent_of_equity_up_to_five_hundred(decimal equity, decimal margin)
    {
        UnexplainedPumpShort.EntryMargin(equity).Should().Be(margin);
    }

    [Fact]
    public void A_coin_listed_less_than_fourteen_days_ago_is_not_shorted()
    {
        var now = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);

        UnexplainedPumpShort.ListingBlock(now.AddDays(-5), now, 14).Should().Contain("Listed 5 days ago");
        UnexplainedPumpShort.ListingBlock(now.AddDays(-14), now, 14).Should().BeNull();
        UnexplainedPumpShort.ListingBlock(DateTimeOffset.MinValue, now, 14).Should().BeNull();
        UnexplainedPumpShort.ListingBlock(null, now, 14).Should().NotBeNull();
        UnexplainedPumpShort.ListingBlock(null, now, 0).Should().BeNull();
    }

    [Fact]
    public void A_normal_coin_needs_no_extra_margin_at_nine_times()
    {
        UnexplainedPumpShort.TopUpMargin(9m, 0.02m, 0m, 1m, 20m).Should().Be(0m);
        UnexplainedPumpShort.TopUpMargin(9m, 0.02m, 0m, 1m, 100m).Should().Be(0m);
    }

    [Fact]
    public void A_five_percent_maintenance_coin_keeps_nine_times_and_adds_margin_until_the_stop_clears_liquidation()
    {
        UnexplainedPumpShort.ShortLiquidationPercent(9m, 0.05m, 0m, 180m).Should().BeLessThan(7.5m);

        var topUp = UnexplainedPumpShort.TopUpMargin(9m, 0.05m, 0m, 1m, 20m);

        topUp.Should().Be(4.12m);
        UnexplainedPumpShort.ShortLiquidationPercent(9m, 0.05m, 0m, 180m, topUp).Should().BeGreaterThan(7.5m);
    }

    [Fact]
    public void A_larger_entry_margin_gets_a_proportionally_larger_top_up()
    {
        var topUp = UnexplainedPumpShort.TopUpMargin(9m, 0.05m, 0m, 1m, 100m);

        topUp.Should().BeApproximately(20.6m, 0.05m);
        UnexplainedPumpShort.ShortLiquidationPercent(9m, 0.05m, 0m, 900m, topUp).Should().BeGreaterThan(7.5m);
    }

    [Fact]
    public void An_open_short_with_room_above_its_stop_gets_no_margin()
    {
        UnexplainedPumpShort.MarginToHoldStop(liquidationPrice: 1.09m, stopPrice: 1.065m, quantity: 180m, maintenanceRate: 0.05m, bufferPercent: 1m)
            .Should().Be(0m);
    }

    [Fact]
    public void Funding_that_pulls_liquidation_under_the_stop_is_paid_back_with_margin()
    {
        var entry = 1m;
        var quantity = 180m;
        var stop = entry * 1.065m;
        var liquidation = 1.06m;

        var amount = UnexplainedPumpShort.MarginToHoldStop(liquidation, stop, quantity, 0.05m, 1m);

        amount.Should().BeGreaterThan(0m);
        var moved = liquidation + amount / (quantity * 1.05m);
        moved.Should().BeGreaterThan(stop * 1.01m);
    }

    [Fact]
    public void Without_the_extra_margin_the_stop_moves_inside_liquidation()
    {
        var liquidation = UnexplainedPumpShort.ShortLiquidationPercent(9m, 0.05m, 0m, 180m);
        var stop = UnexplainedPumpShort.FallbackStopPercent(liquidation, 1m);

        stop.Should().BeGreaterThan(0m);
        stop.Should().BeLessThan(liquidation);
        UnexplainedPumpShort.FallbackStopPercent(9m, 1m).Should().Be(UnexplainedPumpShort.MaxStopPercent);
    }

    [Fact]
    public void A_bounce_back_toward_the_entry_keeps_the_disaster_stop()
    {
        var entry = 0.0189002m;
        var follow = UnexplainedPumpShort.Follow(entry, entry * 0.92m, entry * 1.075m, 20m, 12m, 30m);
        follow.Following.Should().BeFalse();
        follow.Stop.Should().Be(entry * 1.075m);
        UnexplainedPumpShort.BounceExit(follow, entry).Should().BeNull();
    }

    [Fact]
    public void The_shakeout_on_the_way_down_stays_inside_the_wide_trail()
    {
        var entry = 0.2234614m;
        var low = 0.1651m;
        var follow = UnexplainedPumpShort.Follow(entry, low, entry * 1.075m, 20m, 12m, 30m);
        follow.Following.Should().BeTrue();
        follow.Stop.Should().Be(low * 1.20m);
        UnexplainedPumpShort.BounceExit(follow, 0.1947m).Should().BeNull();
    }

    [Fact]
    public void A_deep_drop_trails_twelve_percent_above_the_low()
    {
        var entry = 0.0049151m;
        var low = 0.00295072m;
        var follow = UnexplainedPumpShort.Follow(entry, low, entry * 1.075m, 20m, 12m, 30m);
        follow.Following.Should().BeTrue();
        follow.Stop.Should().Be(low * 1.12m);
        UnexplainedPumpShort.BounceExit(follow, follow.Stop).Should().Contain("turned up");
    }

    [Theory]
    [InlineData(0.70, true)]
    [InlineData(0.40, true)]
    [InlineData(0.723, false)]
    [InlineData(0.39, false)]
    [InlineData(0, false)]
    public void A_fresh_price_must_still_be_thirty_to_sixty_percent_under_the_high(double price, bool inside)
    {
        UnexplainedPumpShort.InEntryZone(1m, (decimal)price, 0.30m, 0.60m).Should().Be(inside);
    }

    [Fact]
    public void Pump_defaults_short_coins_up_150_percent_thirty_to_sixty_percent_off_the_high_checked_every_minute()
    {
        var options = new UnexplainedPumpOptions();
        options.MinRise.Should().Be(1.5m);
        options.PollMinutes.Should().Be(1);
        options.ReversalDrop.Should().Be(0.30m);
        options.MaxDropFromHigh.Should().Be(0.60m);
        options.TrailPercent.Should().Be(30m);
        options.TightTrailPercent.Should().Be(20m);
        options.TightenAfterPercent.Should().Be(30m);
        options.FastTrailAfterPercent.Should().Be(20m);
    }

    [Fact]
    public void The_hold_clock_retires_once_the_drop_is_under_way()
    {
        UnexplainedPumpShort.DumpHasStarted(0.0189002m, 0.016863m, 15m).Should().BeFalse();
        UnexplainedPumpShort.DumpHasStarted(0.0189002m, 0.012388m, 15m).Should().BeTrue();
    }

    [Fact]
    public void The_follow_stop_waits_for_the_five_minute_low_to_close()
    {
        var lowAt = new DateTimeOffset(2026, 11, 3, 3, 47, 0, TimeSpan.Zero);
        UnexplainedPumpShort.BarHasClosed(lowAt, lowAt.AddMinutes(2), UnexplainedPumpShort.TrailBar).Should().BeFalse();
        UnexplainedPumpShort.BarHasClosed(lowAt, new DateTimeOffset(2026, 11, 3, 3, 50, 0, TimeSpan.Zero), UnexplainedPumpShort.TrailBar).Should().BeTrue();
    }

    [Fact]
    public void A_shallow_dip_keeps_the_fifteen_minute_clock()
    {
        var entry = 0.01890m;
        var low = 0.01675m;
        var lowAt = new DateTimeOffset(2026, 11, 2, 3, 47, 0, TimeSpan.Zero);
        UnexplainedPumpShort.TrailBarFor(entry, low, 20m).Should().Be(UnexplainedPumpShort.SlowTrailBar);
        UnexplainedPumpShort.PromoteClosedLow(entry, low, lowAt, 0m, new DateTimeOffset(2026, 11, 2, 3, 50, 0, TimeSpan.Zero), 20m, out _).Should().BeFalse();
        UnexplainedPumpShort.PromoteClosedLow(entry, low, lowAt, 0m, new DateTimeOffset(2026, 11, 2, 4, 0, 0, TimeSpan.Zero), 20m, out var trail).Should().BeTrue();
        trail.Should().Be(low);
    }

    [Fact]
    public void A_turn_up_through_the_closed_five_minute_low_locks_even_when_an_older_stop_is_higher()
    {
        var entry = 0.0598m;
        var lowAt = new DateTimeOffset(2026, 11, 11, 14, 3, 0, TimeSpan.Zero);
        var stillOpen = new DateTimeOffset(2026, 11, 11, 14, 4, 30, TimeSpan.Zero);
        UnexplainedPumpShort.TrailBarFor(entry, 0.03802m, 20m).Should().Be(UnexplainedPumpShort.TrailBar);
        UnexplainedPumpShort.PromoteClosedLow(entry, 0.03802m, lowAt, 0m, stillOpen, 20m, out _).Should().BeFalse();
        UnexplainedPumpShort.PromoteClosedLow(entry, 0.03793m, new DateTimeOffset(2026, 11, 11, 14, 6, 19, TimeSpan.Zero), 0.03802m, new DateTimeOffset(2026, 11, 11, 14, 7, 0, TimeSpan.Zero), 20m, out _).Should().BeFalse();
        UnexplainedPumpShort.PromoteClosedLow(entry, 0.03802m, lowAt, 0m, new DateTimeOffset(2026, 11, 11, 14, 5, 0, TimeSpan.Zero), 20m, out var trail).Should().BeTrue();
        trail.Should().Be(0.03802m);
        var follow = UnexplainedPumpShort.Follow(0.0598m, trail, 0.06429m, 20m, 12m, 30m);
        follow.Following.Should().BeTrue();
        follow.Stop.Should().BeApproximately(0.03802m * 1.12m, 0.0000001m);
        UnexplainedPumpShort.TrailOverrun(follow, 0.04451m, 0.06064m).Should().BeTrue();
    }

    [Fact]
    public void A_rise_still_printing_the_high_is_not_a_short()
    {
        var move = Move(0.060m, 0.059m, 0.020m);
        var turn = UnexplainedPumpShort.Reversal(move!.PumpHigh, 0.059m, [Bar(0.058m)], 0.08m, 0.25m);
        turn.Confirmed.Should().BeFalse();
        turn.Reason.Should().Contain("still open");
    }

    [Fact]
    public void A_rise_under_150_percent_is_ignored()
    {
        UnexplainedPumpShort.Measure(0.045m, 0.040m, Change(0.040m, 0.020m), 1.50m).Should().BeNull();
    }

    [Fact]
    public void A_rise_spread_over_two_days_is_ignored_when_the_last_24_hours_are_under_150()
    {
        UnexplainedPumpShort.Measure(0.028m, 0.022m, Change(0.022m, 0.015m), 1.50m).Should().BeNull();
    }

    [Fact]
    public void A_failed_search_does_not_short()
    {
        var decision = Decide(Move(0.060m, 0.050m, 0.020m), true, PumpNewsVerdict.Incomplete("offline"));
        decision.Signal.Should().Be(UnexplainedPumpSignals.NoTrade);
        decision.Reason.Should().Contain("offline");
    }

    [Fact]
    public void Rss_without_items_is_a_completed_search()
    {
        const string xml = """
            <?xml version="1.0"?>
            <rss><channel></channel></rss>
            """;
        PumpNewsSearch.ReadRss(xml, "google-news").Should().NotBeNull();
        PumpNewsSearch.ReadRss(xml, "google-news")!.Should().BeEmpty();
    }

    [Fact]
    public void Realized_pnl_uses_only_the_fills_that_close_this_short()
    {
        var first = Start;
        var later = Start.AddHours(6);
        var fills = new[]
        {
            new ExchangeFillPnl(first, "SELL", 0.15005m, 103m, 0m),
            new ExchangeFillPnl(first.AddMinutes(20), "BUY", 0.159m, 40m, -0.36m),
            new ExchangeFillPnl(first.AddMinutes(21), "BUY", 0.160m, 63m, -0.63m),
            new ExchangeFillPnl(later, "SELL", 0.080m, 50m, 0m),
            new ExchangeFillPnl(later.AddHours(2), "BUY", 0.100m, 50m, -1.20m)
        };
        PumpRealizedPnl.TryClose(fills, first.AddMinutes(-1), 103m, out var close).Should().BeTrue();
        close.Realized.Should().Be(-0.99m);
        close.ClosedAt.Should().Be(first.AddMinutes(21));
        PumpRealizedPnl.EntryQuantity(fills, first.AddMinutes(-1)).Should().Be(103m);
    }

    [Fact]
    public void An_open_fill_alone_is_not_a_result()
    {
        var fills = new[] { new ExchangeFillPnl(Start, "SELL", 0.043m, 100m, 0m) };
        PumpRealizedPnl.TrySum(fills, Start.AddMinutes(-1), DateTimeOffset.MaxValue, out _).Should().BeFalse();
    }

    [Fact]
    public void Desk_keeps_a_fill_and_only_the_latest_skip_per_coin()
    {
        var older = new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero);
        var newer = older.AddMinutes(5);
        var merged = UnexplainedPumpDeskStore.Merge(
            [
                new UnexplainedPumpCheckRow { At = newer, Coin = "IRYSUSDT", OrderState = "NotSent", Reason = "still high" }
            ],
            [
                new UnexplainedPumpCheckRow { At = older, Coin = "IRYSUSDT", OrderState = "NotSent", Reason = "old" },
                new UnexplainedPumpCheckRow { At = older, Coin = "IRYSUSDT", OrderState = "Filled", Reason = "entered" }
            ]);
        merged.Should().HaveCount(2);
        merged.Should().Contain(row => row.OrderState == "Filled");
        merged.Should().Contain(row => row.Reason == "still high");
        merged.Should().NotContain(row => row.Reason == "old");
    }

    [Fact]
    public void Rss_item_keeps_the_title()
    {
        const string xml = """
            <?xml version="1.0"?>
            <rss><channel><item><title>IRYS lists on Upbit</title><pubDate>Tue, 20 Oct 2026 12:00:00 GMT</pubDate></item></channel></rss>
            """;
        var rows = PumpNewsSearch.ReadRss(xml, "google-news");
        rows.Should().ContainSingle();
        rows![0].Title.Should().Be("IRYS lists on Upbit");
    }

    [Fact]
    public void A_coin_is_shorted_again_only_after_a_new_pump_high()
    {
        var day = new DateTimeOffset(2026, 11, 6, 15, 13, 0, TimeSpan.Zero);
        UnexplainedPumpShort.MayShortThisHigh(false, 0.005535m, null).Should().BeTrue();
        UnexplainedPumpShort.MayShortThisHigh(false, 0.006351m, 0.005535m).Should().BeTrue();
        UnexplainedPumpShort.MayShortThisHigh(false, 0.006351m, 0.006351m).Should().BeFalse();
        UnexplainedPumpShort.MayShortThisHigh(false, 0.011895m, 0.011798m).Should().BeFalse();
        UnexplainedPumpShort.MayShortThisHigh(false, 0.006000m, 0.006351m).Should().BeFalse();
        UnexplainedPumpShort.MayShortThisHigh(true, 0.007000m, 0.006351m).Should().BeFalse();
        var again = UnexplainedPumpShort.ClientOrderId("AKEUSDT", day, 1);
        again.Should().StartWith("pump-");
        again.Should().NotBe(UnexplainedPumpShort.ClientOrderId("AKEUSDT", day));
    }

    [Fact]
    public void After_a_win_a_higher_high_waits_until_the_rise_falls_back_under_the_line()
    {
        UnexplainedPumpShort.ReentryBlock(false, 0.014888m, 0.011798m, cooled: false, wickRetryOpen: false)
            .Should().Be("This pump is still running.");
        UnexplainedPumpShort.ReentryBlock(false, 0.014888m, 0.011798m, cooled: true, wickRetryOpen: false)
            .Should().BeNull();
        UnexplainedPumpShort.ReentryBlock(false, 0.012000m, 0.011798m, cooled: true, wickRetryOpen: false)
            .Should().Be("This pump was already shorted.");
        UnexplainedPumpShort.RiseHasEnded(180m, 100m, Change(100m, 80m), 1.50m).Should().BeTrue();
        UnexplainedPumpShort.RiseHasEnded(240m, 100m, Change(100m, 80m), 1.50m).Should().BeFalse();
        UnexplainedPumpShort.RiseHasEnded(180m, 0m, 10m, 1.50m).Should().BeFalse();
    }

    [Fact]
    public void A_stop_in_the_first_fifteen_minutes_with_no_favorable_move_retries_that_high_once()
    {
        UnexplainedPumpShort.WickStop(0.004853m, 0.004853m, TimeSpan.FromMinutes(8)).Should().BeTrue();
        UnexplainedPumpShort.WickStop(0.004853m, 0m, TimeSpan.FromMinutes(8)).Should().BeTrue();
        UnexplainedPumpShort.WickStop(0.004853m, 0.004853m * 0.995m, TimeSpan.FromMinutes(10)).Should().BeTrue();
        UnexplainedPumpShort.WickStop(0.005082m, 0.005082m * 0.99m, TimeSpan.FromMinutes(10)).Should().BeFalse();
        UnexplainedPumpShort.WickStop(0.005082m, 0.005082m * 0.915m, TimeSpan.FromMinutes(10)).Should().BeFalse();
        UnexplainedPumpShort.WickStop(0.004853m, 0.004853m, TimeSpan.FromMinutes(16)).Should().BeFalse();
        UnexplainedPumpShort.ReentryBlock(false, 0.006351m, 0.005535m, cooled: false, wickRetryOpen: true)
            .Should().BeNull();
        UnexplainedPumpShort.ReentryBlock(false, 0.006351m, 0.006351m, cooled: false, wickRetryOpen: false)
            .Should().Be("This pump is still running.");
    }

    [Fact]
    public void A_loss_is_shorted_again_in_the_same_pump_once()
    {
        UnexplainedPumpShort.LossReentry(cooled: false, wickRetryOpen: false, lost: true, lossReentries: 0).Should().BeTrue();
        UnexplainedPumpShort.ReentryBlock(false, 0.00745m, 0.00745m, cooled: false, wickRetryOpen: false, lost: true, lossReentries: 0)
            .Should().BeNull();
        UnexplainedPumpShort.LossReentry(cooled: false, wickRetryOpen: false, lost: true, lossReentries: 1).Should().BeFalse();
        UnexplainedPumpShort.ReentryBlock(false, 0.012255m, 0.00745m, cooled: false, wickRetryOpen: false, lost: true, lossReentries: 1)
            .Should().Be("This pump already lost 2 shorts. It waits for the rise to cool.");
        UnexplainedPumpShort.ReentryBlock(false, 0.014888m, 0.011798m, cooled: false, wickRetryOpen: false, lost: false, lossReentries: 0)
            .Should().Be("This pump is still running.");
        UnexplainedPumpShort.ReentryBlock(true, 0.012255m, 0.00745m, cooled: false, wickRetryOpen: false, lost: true, lossReentries: 0)
            .Should().Be("This coin already has an open pump short.");
    }

    [Fact]
    public void A_closed_bar_eight_to_twenty_five_percent_under_the_high_is_the_turn()
    {
        var open = new DateTimeOffset(2026, 11, 6, 18, 0, 0, TimeSpan.Zero);
        var high = 0.250m;
        var close = high * 0.88m;
        var bars = new[] { Candle(open, high, close, close) };
        var turn = UnexplainedPumpShort.Reversal(high, close, bars, 0.08m, 0.25m);
        turn.Confirmed.Should().BeTrue();
    }

    [Fact]
    public void A_dip_under_eight_percent_is_not_a_turn_yet()
    {
        var open = new DateTimeOffset(2026, 11, 6, 18, 0, 0, TimeSpan.Zero);
        var high = 0.250m;
        var close = high * 0.96m;
        var bars = new[] { Candle(open, high, close, close) };
        var turn = UnexplainedPumpShort.Reversal(high, close, bars, 0.08m, 0.25m);
        turn.Confirmed.Should().BeFalse();
        turn.Reason.Should().Contain("within");
    }

    [Fact]
    public void A_drop_past_twenty_five_percent_has_already_run()
    {
        var open = new DateTimeOffset(2026, 11, 8, 23, 45, 0, TimeSpan.Zero);
        var high = 0.021344m;
        var close = high * 0.55m;
        var bars = new[] { Candle(open, high, close, close) };
        var turn = UnexplainedPumpShort.Reversal(high, close, bars, 0.08m, 0.25m);
        turn.Confirmed.Should().BeFalse();
        turn.Reason.Should().Contain("already");
    }

    [Fact]
    public void The_pump_stays_valid_until_the_24_hour_base_climbs_through_the_line()
    {
        var now = new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero);
        var bars = Day(now, openAt: at => at == now.AddHours(-24).AddMinutes(30) || at > now.AddHours(-24).AddMinutes(30) ? 20m : 10m, highAt: at => at == now.AddMinutes(-15) ? 30m : 10m);
        var until = UnexplainedPumpShort.ValidUntil(bars, 30m, 1.5m, now);
        until.Should().Be(now.AddMinutes(30));
    }

    [Fact]
    public void A_dip_under_the_line_does_not_end_the_pump_when_the_rise_comes_back()
    {
        var now = new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero);
        var cheapAgain = now.AddHours(-24).AddMinutes(30);
        var finalJump = now.AddHours(-24).AddMinutes(45);
        var bars = Day(
            now,
            openAt: at => at == now.AddHours(-24).AddMinutes(15) || at >= finalJump ? 20m : 10m,
            highAt: at => at == now.AddMinutes(-15) ? 30m : 10m);
        bars.Single(bar => bar.OpenTime == cheapAgain).Open = 10m;
        var until = UnexplainedPumpShort.ValidUntil(bars, 30m, 1.5m, now);
        until.Should().Be(now.AddMinutes(45));
    }

    [Fact]
    public void No_bars_leave_the_time_left_unknown()
    {
        UnexplainedPumpShort.ValidUntil([], 30m, 1.5m, Start).Should().BeNull();
    }

    private static List<MarketCandle> Day(DateTimeOffset now, Func<DateTimeOffset, decimal> openAt, Func<DateTimeOffset, decimal> highAt)
    {
        var bars = new List<MarketCandle>();
        for (var at = now.AddHours(-24); at < now; at = at.AddMinutes(15))
        {
            var open = openAt(at);
            var high = Math.Max(highAt(at), open);
            bars.Add(Candle(at, high, Math.Min(open, high), open));
        }

        return bars;
    }

    [Fact]
    public void The_add_is_half_the_first_usdt_size_from_25_percent_under_the_entry()
    {
        UnexplainedPumpShort.AddDue(100m, 75.01m, 25m).Should().BeFalse();
        UnexplainedPumpShort.AddDue(100m, 75m, 25m).Should().BeTrue();
        UnexplainedPumpShort.AddDue(100m, 50m, 0m).Should().BeFalse("zero turns it off");

        UnexplainedPumpShort.AddQuantity(100m, 10m, 75m, 0.5m, 0.1m, 0.1m, 5m).Should().Be(6.6m);
        UnexplainedPumpShort.AddQuantity(100m, 10m, 75m, 0.5m, 0.1m, 10m, 5m).Should().Be(0m, "under the minimum quantity");
        UnexplainedPumpShort.AddQuantity(100m, 0.1m, 75m, 0.5m, 0.01m, 0.01m, 5.1m).Should().Be(0m, "under the minimum notional");
        UnexplainedPumpShort.AverageEntry(100m, 10m, 75m, 10m).Should().Be(87.5m);
    }

    [Fact]
    public void Liquidation_after_the_add_matches_the_isolated_formula()
    {
        // Wallet 1000/9 on 10 coins from 100, then 500/9 more on 6.25 coins from 80. Maintenance 2%.
        var before = (10m * 100m + 1000m / 9m) / (10m * 1.02m);
        var after = (1000m + 500m + 1500m / 9m) / (16.25m * 1.02m);

        UnexplainedPumpShort.LiquidationAfterAdd(before, 10m, 80m, 6.25m, 9m, 0.02m).Should().BeApproximately(after, 0.0001m);
        UnexplainedPumpShort.LiquidationAfterAdd(0m, 10m, 80m, 6.25m, 9m, 0.02m).Should().Be(0m);
    }

    private static UnexplainedPumpDecision Decide(PumpMove? move, bool stalled, PumpNewsVerdict news) =>
        UnexplainedPumpShort.Decide("IRYSUSDT", move, stalled, news, move?.PumpHigh * 0.8m ?? 0m, 20_000_000m, Options);

    private static PumpMove? Move(decimal high24h, decimal last, decimal base24) =>
        UnexplainedPumpShort.Measure(high24h, last, Change(last, base24), Options.MinRise);

    private static decimal Change(decimal last, decimal basePrice) =>
        (last / basePrice - 1m) * 100m;

    private static MarketCandle Candle(DateTimeOffset open, decimal high, decimal low, decimal close) =>
        new()
        {
            OpenTime = open,
            CloseTime = open.AddMinutes(15),
            Open = close,
            High = high,
            Low = low,
            Close = close,
            IsClosed = true,
            Timeframe = Timeframe.FifteenMinutes
        };

    private static MarketCandle Bar(decimal high) =>
        new()
        {
            OpenTime = Start,
            CloseTime = Start.AddMinutes(15),
            Open = high,
            High = high,
            Low = high,
            Close = high,
            IsClosed = true,
            Timeframe = Timeframe.FifteenMinutes
        };
}
