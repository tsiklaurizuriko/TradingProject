using FluentAssertions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.News;
using Xunit;

namespace TradingPlatform.NewsTests;

public sealed class NewsRealizedPnlTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_long_is_closed_by_sell_fills_after_the_entry()
    {
        var fills = new List<ExchangeFillPnl>
        {
            new(Start.AddMinutes(-5), "SELL", 99m, 1m, -2m),
            new(Start, "BUY", 100m, 1m, 0m),
            new(Start.AddHours(1), "SELL", 94m, 0.6m, -3.6m),
            new(Start.AddHours(1).AddSeconds(1), "SELL", 94m, 0.4m, -2.4m)
        };

        NewsRealizedPnl.TryClose(fills, Start, 1m, "LONG", out var close).Should().BeTrue();
        close.Realized.Should().Be(-6m);
        close.AveragePrice.Should().Be(94m);
        close.ClosedAt.Should().Be(Start.AddHours(1).AddSeconds(1));
        NewsRealizedPnl.ExitReason(close.AveragePrice, 94m, 112m).Should().Be("stop");
    }

    [Fact]
    public void A_short_is_closed_by_buy_fills()
    {
        var fills = new List<ExchangeFillPnl>
        {
            new(Start, "SELL", 100m, 2m, 0m),
            new(Start.AddHours(3), "BUY", 88m, 2m, 24m)
        };

        NewsRealizedPnl.TryClose(fills, Start, 2m, "SHORT", out var close).Should().BeTrue();
        close.Realized.Should().Be(24m);
        NewsRealizedPnl.ExitReason(close.AveragePrice, 106m, 88m).Should().Be("take");
    }

    [Fact]
    public void A_partial_close_is_not_settled()
    {
        var fills = new List<ExchangeFillPnl> { new(Start.AddHours(1), "SELL", 101m, 0.5m, 0.5m) };
        NewsRealizedPnl.TryClose(fills, Start, 1m, "LONG", out _).Should().BeFalse();
    }

    [Fact]
    public void A_close_far_from_both_protective_prices_is_manual()
    {
        NewsRealizedPnl.ExitReason(101m, 94m, 112m).Should().Be("manual");
    }
}
