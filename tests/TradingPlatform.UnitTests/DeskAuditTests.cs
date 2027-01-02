using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TradingPlatform.Application.Abstractions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Binance;
using TradingPlatform.Bots;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Exchanges;
using TradingPlatform.Domain.Identity;
using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.News;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Infrastructure.Persistence;
using TradingPlatform.MarketData;
using TradingPlatform.News;
using TradingPlatform.Risk;
using TradingPlatform.Strategies.Engine;
using TradingPlatform.Trading;
using Xunit;

namespace TradingPlatform.UnitTests;

/// <summary>Desk order handling against a fake exchange: unknown results, restarts, and who owns the open position.</summary>
public sealed class DeskAuditTests : IDisposable
{
    private const string Coin = "ABCUSDT";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "desk-audit-" + Guid.NewGuid().ToString("N"));
    private readonly FakeExchange _exchange = new();
    private readonly ITradingStore _store = Substitute.For<ITradingStore>();
    private readonly IPublicMarketDataClient _market = Substitute.For<IPublicMarketDataClient>();
    private readonly LiveAccountCache _cache = new();
    private readonly ServiceProvider _services;

    public DeskAuditTests()
    {
        Directory.CreateDirectory(_root);
        _store.GetFirstAdminAsync(Arg.Any<CancellationToken>()).Returns(new User());
        _store.GetNewsRiskAsync(Arg.Any<CancellationToken>()).Returns(Profile());
        _store.GetSettingsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, string>());
        _market.GetServerTimeAsync(Arg.Any<CancellationToken>()).Returns(_ => (DateTimeOffset?)DateTimeOffset.UtcNow);
        _market.GetLastPriceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(100m);
        _market.GetUsdtUniverseAsync(Arg.Any<CancellationToken>()).Returns([Filter()]);
        var credentials = Substitute.For<IExchangeCredentialStore>();
        credentials.GetLiveAccountAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new ExchangeAccount());
        var factory = Substitute.For<IExchangeConnectorFactory>();
        factory.Create(Arg.Any<TradingMode>(), Arg.Any<Guid?>()).Returns(_exchange);
        var reconciliation = new ReconciliationState();
        reconciliation.Succeed("test", DateTimeOffset.UtcNow);
        var database = Guid.NewGuid().ToString("N");
        _services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(_store)
            .AddSingleton(_market)
            .AddSingleton<ILiveAccountCache>(_cache)
            .AddSingleton(Substitute.For<IExchangeAccountService>())
            .AddSingleton(credentials)
            .AddSingleton(factory)
            .AddSingleton(reconciliation)
            .AddSingleton<IRiskEngine, RiskEngine>()
            .AddSingleton<IWorkerLease, InProcessWorkerLease>()
            .AddSingleton(Options.Create(new TradingOptions { LiveTradingEnabled = true, ReconciliationMaxAgeSeconds = 600 }))
            .AddDbContext<TradingDbContext>(options => options.UseInMemoryDatabase(database))
            .AddScoped<NewsDatabase>()
            .BuildServiceProvider();
    }

    public void Dispose()
    {
        _services.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ---- Ownership ----

    [Fact]
    public void A_hand_placed_order_does_not_take_the_position_from_the_desk() =>
        DeskOwnership.Owns("pump-a", "Short", 10m, 100m, "Short", 10m, 100m, ["pump-a-s2", "web_take"]).Should().BeTrue();

    [Fact]
    public void A_hand_placed_order_does_not_take_a_position_whose_own_stop_is_missing() =>
        DeskOwnership.Owns("pump-a", "Short", 10m, 100m, "Short", 10m, 100m, ["web_take"]).Should().BeTrue();

    [Fact]
    public void A_position_reopened_by_hand_is_not_the_desks() =>
        DeskOwnership.Owns("pump-a", "Short", 10m, 100m, "Short", 10m, 104m, []).Should().BeFalse();

    [Theory]
    [InlineData("Long", 10)]
    [InlineData("Short", 11)]
    public void Another_side_or_a_larger_size_is_not_the_desks(string side, int quantity) =>
        DeskOwnership.Owns("pump-a", "Short", 10m, 100m, side, quantity, 100m, ["pump-a-sl"]).Should().BeFalse();

    [Fact]
    public void An_unknown_entry_price_falls_back_to_the_resting_orders()
    {
        DeskOwnership.Owns("pump-a", "Short", 10m, 0m, "Short", 10m, 100m, ["web_1"]).Should().BeFalse();
        DeskOwnership.Owns("pump-a", "Short", 10m, 0m, "Short", 10m, 100m, []).Should().BeTrue();
        DeskOwnership.IsOwnOrder("pump-ab-sl", "pump-a").Should().BeFalse();
    }

    [Fact]
    public async Task Cancelling_own_orders_leaves_the_hand_placed_one()
    {
        _exchange.Orders.AddRange([Resting("pump-a-s1"), Resting("web_take")]);

        await DeskOwnership.CancelOwnOrdersAsync(_exchange, Coin, "pump-a", CancellationToken.None);

        _exchange.Orders.Select(order => order.ClientOrderId).Should().Equal("web_take");
        _exchange.CancelledAll.Should().BeFalse();
    }

    // ---- Entry gate and run switch ----

    [Fact]
    public async Task Two_desks_cannot_hold_one_coin_at_the_same_time()
    {
        var first = await DeskEntryGate.HoldAsync("GATEUSDT", CancellationToken.None);
        var second = DeskEntryGate.HoldAsync("gateusdt", CancellationToken.None);
        await Task.Delay(50);
        second.IsCompleted.Should().BeFalse();

        first.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    [Fact]
    public async Task A_coin_is_busy_when_held_ordered_or_unreadable()
    {
        (await DeskEntryGate.BusyAsync(_exchange, Coin, CancellationToken.None)).Should().BeNull();

        _exchange.Orders.Add(Resting("web_1"));
        (await DeskEntryGate.BusyAsync(_exchange, Coin, CancellationToken.None)).Should().Contain("open order");

        _exchange.Positions.Add(Position(PositionSide.Long, 1m, 100m));
        (await DeskEntryGate.BusyAsync(_exchange, Coin, CancellationToken.None)).Should().Contain("open position");

        _exchange.PositionsFail = true;
        (await DeskEntryGate.BusyAsync(_exchange, Coin, CancellationToken.None)).Should().Contain("could not confirm");
    }

    [Fact]
    public async Task A_stopped_desk_stays_stopped_when_the_setting_cannot_be_read()
    {
        _store.GetSettingsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyDictionary<string, string>>(_ => throw new InvalidOperationException("database is down"));

        (await DeskRunSwitch.IsOnAsync(_store, DeskRunSwitch.PumpKey, CancellationToken.None)).Should().BeFalse();
    }

    // ---- Binance reads ----

    [Fact]
    public void Open_orders_hold_regular_and_algo_orders_of_the_coin()
    {
        var regular = JsonDocument.Parse("""[{"symbol":"ABCUSDT","clientOrderId":"web_1","orderId":1,"side":"SELL","type":"LIMIT","status":"NEW","origQty":"2","executedQty":"0","price":"5"}]""").RootElement;
        var algo = JsonDocument.Parse("""[{"symbol":"ABCUSDT","clientAlgoId":"pump-a-sl","algoId":2,"side":"BUY","algoStatus":"NEW"},{"symbol":"XYZUSDT","clientAlgoId":"news-b-sl","algoId":3,"side":"SELL","algoStatus":"NEW"}]""").RootElement;

        BinanceLiveExchangeConnector.ReadOpenOrders(regular, algo, Coin).Select(order => order.ClientOrderId).Should().Equal("web_1", "pump-a-sl");
    }

    [Fact]
    public void Open_orders_that_are_not_a_list_are_an_error_not_an_empty_book()
    {
        var broken = JsonDocument.Parse("""{"code":-1000,"msg":"x"}""").RootElement;
        var empty = JsonDocument.Parse("[]").RootElement;

        FluentActions.Invoking(() => BinanceLiveExchangeConnector.ReadOpenOrders(empty, broken, Coin)).Should().Throw<DomainException>();
    }

    [Fact]
    public void A_coin_by_coin_position_read_also_asks_for_desk_and_hand_coins()
    {
        var previous = new LiveAccountSnapshot { OpenPositions = [Live("Short", 1m, 100m)] };
        var order = new LiveOpenOrder("XYZUSDT", "Buy", "STOP_MARKET", "NEW", 1m, 0m, 1m, "1", "fund-a-sl", DateTimeOffset.UtcNow, "Futures");

        ExchangeAccountService.KnownCoins(previous, [order]).Should().BeEquivalentTo(Coin, "XYZUSDT");
    }

    [Fact]
    public async Task A_market_order_that_is_still_filling_is_read_until_it_is_done()
    {
        var handler = new PartialFillHandler();
        var client = new BinanceSignedRestClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.desk-audit.example/") },
            new OneClientFactory(new HttpClient(handler) { BaseAddress = new Uri("https://fapi.desk-audit.example/") }),
            NullLogger<BinanceSignedRestClient>.Instance,
            new ConfigurationBuilder().Build());
        var keys = Substitute.For<IExchangeCredentialStore>();
        keys.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(("key", "secret"));
        var connector = new BinanceLiveExchangeConnector(client, keys, _market, Guid.NewGuid());

        var order = await connector.PlaceOrderAsync(DeskOrders.ReduceOnlyMarket("pump-a-tm", Coin, OrderSide.Buy, 10m));

        order.FilledQuantity.Should().Be(10m);
        order.Status.Should().Be(OrderStatus.Filled);
        handler.Posts.Should().Be(1);
    }

    // ---- Pump Shorts ----

    [Fact]
    public async Task Pump_ticket_is_on_disk_before_the_order_and_survives_a_timeout()
    {
        string? onDisk = null;
        _exchange.OnPlace = _ =>
        {
            onDisk = File.ReadAllText(PumpState);
            throw new DomainException(ErrorCodes.ExchangeUnavailable, "timeout");
        };

        await SubmitPumpAsync();

        onDisk.Should().NotBeNull();
        Tickets(onDisk!).Single()["Pending"]!.GetValue<bool>().Should().BeTrue();
        Tickets(File.ReadAllText(PumpState)).Single()["Closed"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Pump_ticket_is_dropped_when_Binance_refuses_the_order()
    {
        _exchange.OnPlace = _ => throw new DomainException(ErrorCodes.OrderRejected, "-2019 margin is insufficient");

        await SubmitPumpAsync();

        Tickets(File.ReadAllText(PumpState)).Should().BeEmpty();
    }

    [Fact]
    public async Task Pump_fill_is_saved_with_its_stop_and_the_real_entry_time()
    {
        var before = DateTimeOffset.UtcNow;
        _exchange.OnPlace = request => Fill(request.ClientOrderId, request.Quantity, 99m);

        await SubmitPumpAsync(cycleStart: before.AddMinutes(-10));

        var ticket = Tickets(File.ReadAllText(PumpState)).Single();
        ticket["Pending"]!.GetValue<bool>().Should().BeFalse();
        ticket["Entry"]!.GetValue<decimal>().Should().Be(99m);
        ticket["RestingStop"]!.GetValue<decimal>().Should().BeGreaterThan(99m);
        ticket["EnteredAt"]!.GetValue<DateTimeOffset>().Should().BeOnOrAfter(before);
    }

    [Fact]
    public async Task Pump_does_not_enter_a_coin_that_was_taken_after_the_snapshot()
    {
        _exchange.Positions.Add(Position(PositionSide.Long, 1m, 100m));

        await SubmitPumpAsync();

        _exchange.Placed.Should().BeEmpty();
    }

    [Fact]
    public async Task Pump_does_not_enter_after_the_operator_pressed_stop()
    {
        _store.GetSettingsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, string> { [DeskRunSwitch.PumpKey] = "false" });

        await SubmitPumpAsync();

        _exchange.Placed.Should().BeEmpty();
    }

    [Fact]
    public async Task Pump_entry_confirmed_after_a_restart_gets_its_stop()
    {
        WritePump(PumpTicket(ticket => ticket["Pending"] = true));
        _exchange.Lookups["pump-a"] = OrderLookup.Found(Fill("pump-a", 10m, 100m));
        SetAccount([Live("Short", 10m, 100m)], []);

        await RunPumpAsync(() => _exchange.Stops.Count > 0 && !Tickets(File.ReadAllText(PumpState)).Single()["StopExposed"]!.GetValue<bool>());

        _exchange.Stops.Should().ContainSingle();
        Tickets(File.ReadAllText(PumpState)).Single()["Pending"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Pump_keeps_an_entry_Binance_cannot_answer_for_and_drops_one_it_never_got()
    {
        WritePump(
            PumpTicket(ticket => ticket["Pending"] = true),
            PumpTicket(ticket =>
            {
                ticket["Pending"] = true;
                ticket["Symbol"] = "XYZUSDT";
                ticket["ClientOrderId"] = "pump-b";
            }));
        _exchange.Lookups["pump-a"] = OrderLookup.Unavailable("429");
        _exchange.Lookups["pump-b"] = OrderLookup.Absent("-2013");
        SetAccount([], []);

        await RunPumpAsync(() => Tickets(File.ReadAllText(PumpState)).Count == 1);

        Tickets(File.ReadAllText(PumpState)).Single()["ClientOrderId"]!.GetValue<string>().Should().Be("pump-a");
    }

    [Fact]
    public async Task Pump_keeps_its_short_when_the_operator_adds_an_order_by_hand()
    {
        WritePump(PumpTicket(ticket => ticket["RestingStop"] = 106.5m));
        SetAccount([Live("Short", 10m, 100m)], ["pump-a-sl", "web_take"]);

        await RunPumpAsync(DeskPublished);

        Tickets(File.ReadAllText(PumpState)).Single()["Closed"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Pump_leaves_a_short_the_operator_opened_after_its_own_one_closed()
    {
        WritePump(PumpTicket(ticket => ticket["EnteredAt"] = DateTimeOffset.UtcNow.AddDays(-5)));
        SetAccount([Live("Short", 10m, 120m)], []);

        await RunPumpAsync(DeskPublished);

        Tickets(File.ReadAllText(PumpState)).Single()["Closed"]!.GetValue<bool>().Should().BeTrue();
        _exchange.Placed.Should().BeEmpty();
        _exchange.Stops.Should().BeEmpty();
    }

    // ---- Pump Shorts: the add to a winner ----

    [Fact]
    public async Task Pump_adds_half_its_size_once_and_moves_the_stop_to_the_first_entry()
    {
        WritePump(PumpTicket(ticket => ticket["RestingStop"] = 106.5m));
        SetWinner(74m);
        _exchange.Positions.Add(Position(PositionSide.Short, 10m, 100m));
        _exchange.Orders.Add(Resting("pump-a-sl"));
        _exchange.OnPlace = request => Fill(request.ClientOrderId, request.Quantity, 74m);

        await RunPumpAsync(() => Added() && DeskPublished(), enabled: true);

        var order = _exchange.Placed.Should().ContainSingle().Subject;
        order.ClientOrderId.Should().Be("pump-a-add");
        order.Side.Should().Be(OrderSide.Sell);
        order.ReduceOnly.Should().BeFalse();
        order.Quantity.Should().Be(6.756m, "half of the first 1000 USDT at 74");
        var ticket = Tickets(File.ReadAllText(PumpState)).Single();
        ticket["Entry"]!.GetValue<decimal>().Should().Be(100m);
        ticket["Quantity"]!.GetValue<decimal>().Should().Be(16.756m);
        ticket["AverageEntry"]!.GetValue<decimal>().Should().BeApproximately(89.517m, 0.001m);
        ticket["RestingStop"]!.GetValue<decimal>().Should().Be(100m);
        ticket["StopExposed"]!.GetValue<bool>().Should().BeFalse();
        ticket["Closed"]!.GetValue<bool>().Should().BeFalse();
        _exchange.Stops.Should().ContainSingle();
    }

    [Theory]
    [InlineData(76, true)]
    [InlineData(74, false)]
    public async Task Pump_does_not_add_before_the_level_or_while_the_desk_is_off(int price, bool enabled)
    {
        WritePump(PumpTicket(ticket => ticket["RestingStop"] = 106.5m));
        SetWinner(price);
        _exchange.Positions.Add(Position(PositionSide.Short, 10m, 100m));

        await RunPumpAsync(DeskPublished, enabled);

        _exchange.Placed.Should().BeEmpty();
        Tickets(File.ReadAllText(PumpState)).Single()["Closed"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Pump_does_not_add_to_a_short_the_operator_cut_by_hand()
    {
        WritePump(PumpTicket(ticket => ticket["RestingStop"] = 106.5m));
        SetWinner(74m);
        _exchange.Positions.Add(Position(PositionSide.Short, 4m, 100m));

        await RunPumpAsync(DeskPublished, enabled: true);

        _exchange.Placed.Should().BeEmpty();
    }

    [Fact]
    public async Task Pump_add_that_Binance_refuses_is_not_tried_again()
    {
        WritePump(PumpTicket(ticket => ticket["RestingStop"] = 106.5m));
        SetWinner(74m);
        _exchange.Positions.Add(Position(PositionSide.Short, 10m, 100m));
        _exchange.OnPlace = _ => throw new DomainException(ErrorCodes.OrderRejected, "-2019 margin is insufficient");

        await RunPumpAsync(DeskPublished, enabled: true);

        var ticket = Tickets(File.ReadAllText(PumpState)).Single();
        ticket["AddRefused"]!.GetValue<bool>().Should().BeTrue();
        ticket["AddPending"]!.GetValue<bool>().Should().BeFalse();
        ticket["Quantity"]!.GetValue<decimal>().Should().Be(10m);
        ticket["RestingStop"]!.GetValue<decimal>().Should().Be(106.5m);
        _exchange.Placed.Should().ContainSingle();
    }

    [Fact]
    public async Task Pump_add_with_an_unknown_result_is_settled_by_its_client_id_and_not_sent_again()
    {
        WritePump(PumpTicket(PendingAdd));
        SetAccount([new LiveOpenPosition(Coin, "Short", 16.756m, 89.52m, 74m, 0m, "Futures")], ["pump-a-sl"]);
        _exchange.Lookups["pump-a-add"] = OrderLookup.Found(Fill("pump-a-add", 6.756m, 74m));

        await RunPumpAsync(() => Added() && DeskPublished(), enabled: true);

        var ticket = Tickets(File.ReadAllText(PumpState)).Single();
        ticket["Quantity"]!.GetValue<decimal>().Should().Be(16.756m);
        ticket["RestingStop"]!.GetValue<decimal>().Should().Be(100m);
        ticket["Closed"]!.GetValue<bool>().Should().BeFalse();
        _exchange.Placed.Should().BeEmpty();
    }

    [Fact]
    public async Task Pump_keeps_its_short_while_the_add_cannot_be_read()
    {
        WritePump(PumpTicket(PendingAdd));
        SetAccount([new LiveOpenPosition(Coin, "Short", 16.756m, 89.6m, 74m, 0m, "Futures")], ["pump-a-sl"]);

        await RunPumpAsync(DeskPublished, enabled: true);

        var ticket = Tickets(File.ReadAllText(PumpState)).Single();
        ticket["Closed"]!.GetValue<bool>().Should().BeFalse();
        ticket["AddPending"]!.GetValue<bool>().Should().BeTrue();
        _exchange.Placed.Should().BeEmpty();
    }

    [Fact]
    public async Task Pump_closes_the_add_too_when_the_account_read_is_from_before_it()
    {
        WritePump(PumpTicket(ticket =>
        {
            ticket["Quantity"] = 16.756m;
            ticket["AverageEntry"] = 89.517m;
            ticket["AddedAt"] = DateTimeOffset.UtcNow;
            ticket["DisasterStop"] = 100m;
            ticket["RestingStop"] = 100m;
            ticket["EnteredAt"] = DateTimeOffset.UtcNow.AddHours(-49);
        }));
        SetWinner(80m);
        _exchange.OnPlace = request => Fill(request.ClientOrderId, request.Quantity, 80m);

        await RunPumpAsync(() => Tickets(File.ReadAllText(PumpState)).Single()["Closed"]!.GetValue<bool>());

        _exchange.Placed.Should().ContainSingle().Which.Quantity.Should().Be(16.756m);
    }

    // ---- Funding Take ----

    [Fact]
    public async Task Funding_closes_the_flipped_side_when_the_flip_result_was_not_saved()
    {
        WriteFunding("Receive", flipSent: true);
        _exchange.Positions.Add(Position(PositionSide.Short, 10m, 100m));
        _exchange.Lookups["fund-a-fl"] = OrderLookup.Found(Fill("fund-a-fl", 20m, 100m));

        await RunFundingAsync();

        var order = _exchange.Placed.Should().ContainSingle().Subject;
        order.ReduceOnly.Should().BeTrue();
        order.Side.Should().Be(OrderSide.Buy);
        _exchange.Positions.Should().BeEmpty();
    }

    [Fact]
    public async Task Funding_leaves_an_opposite_position_when_its_flip_never_reached_Binance()
    {
        WriteFunding("Receive", flipSent: true);
        _exchange.Positions.Add(Position(PositionSide.Short, 10m, 100m));
        _exchange.Lookups["fund-a-fl"] = OrderLookup.Absent("-2013");

        await RunFundingAsync();

        _exchange.Placed.Should().BeEmpty();
        _exchange.CancelledAll.Should().BeFalse();
    }

    [Fact]
    public async Task Funding_leaves_a_position_reopened_by_hand_after_its_stop()
    {
        WriteFunding("Opposite", flipSent: true);
        _exchange.Positions.Add(Position(PositionSide.Short, 10m, 103m));

        await RunFundingAsync();

        _exchange.Placed.Should().BeEmpty();
        _exchange.Positions.Should().ContainSingle();
    }

    [Fact]
    public async Task Funding_closes_its_own_side_and_keeps_a_hand_placed_order()
    {
        WriteFunding("Opposite", flipSent: true);
        _exchange.Positions.Add(Position(PositionSide.Short, 10m, 100m));
        _exchange.Orders.AddRange([Resting("fund-a-sl"), Resting("web_take")]);

        await RunFundingAsync();

        _exchange.Placed.Should().ContainSingle().Which.ReduceOnly.Should().BeTrue();
        _exchange.Orders.Select(order => order.ClientOrderId).Should().Equal("web_take");
    }

    [Fact]
    public async Task Funding_checks_the_owner_even_when_the_first_position_reads_fail()
    {
        WriteFunding("Opposite", flipSent: true);
        _exchange.PositionFailures = 3;
        _exchange.Positions.Add(Position(PositionSide.Long, 50m, 100m));

        await RunFundingAsync();

        _exchange.Placed.Should().BeEmpty();
        _exchange.CancelledAll.Should().BeFalse();
    }

    // ---- News ----

    [Fact]
    public async Task News_timeout_that_filled_is_found_and_protected()
    {
        _exchange.OnPlace = request =>
        {
            _exchange.Lookups[request.ClientOrderId] = OrderLookup.Found(Fill(request.ClientOrderId, request.Quantity, 101m));
            _exchange.Positions.Add(Position(PositionSide.Long, request.Quantity, 101m));
            throw new DomainException(ErrorCodes.ExchangeUnavailable, "timeout");
        };

        await PersistNewsAsync();

        var row = await SingleNewsRowAsync();
        row.OrderFilledAtUtc.Should().NotBeNull();
        row.EntryPrice.Should().Be(101m);
        row.Status.Should().Be("Filled");
        _exchange.Stops.Should().ContainSingle();
    }

    [Fact]
    public async Task News_order_with_no_answer_stays_on_record_and_is_not_sent_twice()
    {
        _exchange.OnPlace = _ => throw new DomainException(ErrorCodes.ExchangeUnavailable, "timeout");

        await PersistNewsAsync();
        await PersistNewsAsync();

        (await SingleNewsRowAsync()).Status.Should().Be("SENDING");
        _exchange.Placed.Should().ContainSingle();
    }

    [Fact]
    public async Task News_order_Binance_refused_does_not_use_up_an_open_position_slot()
    {
        _exchange.OnPlace = _ => throw new DomainException(ErrorCodes.OrderRejected, "-2019 margin is insufficient");

        await PersistNewsAsync();

        (await SingleNewsRowAsync()).Status.Should().Be("NOT_SENT");
        using var scope = _services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<NewsDatabase>().OpenPositionCountAsync(null, DateTimeOffset.UtcNow, CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task News_counts_only_what_is_open_now()
    {
        var now = DateTimeOffset.UtcNow;
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        for (var i = 0; i < 3; i++)
        {
            db.NewsTradingSignals.Add(new NewsTradingSignal { Symbol = $"OLD{i}USDT", RiskDecision = "Approved", OrderDecision = "Filled", SignalTimeUtc = now.AddDays(-i - 1) });
        }

        void Row(string symbol, string status, DateTimeOffset? filled, DateTimeOffset? closed = null) =>
            db.NewsTradeExecutions.Add(new NewsTradeExecution
            {
                EventDedupKey = symbol,
                Symbol = symbol,
                Side = "LONG",
                ClientOrderId = "news-" + symbol,
                Status = status,
                OrderRequestedAtUtc = filled ?? now.AddMinutes(-1),
                OrderFilledAtUtc = filled,
                ClosedAtUtc = closed
            });

        Row("CLOSEDUSDT", "Filled", now.AddHours(-5), now.AddHours(-1));
        Row("REFUSEDUSDT", "NOT_SENT", null);
        Row("OPENUSDT", "Filled", now.AddHours(-1));
        Row("STOPPEDUSDT", "Filled", now.AddHours(-1));
        Row("JUSTFILLEDUSDT", "Filled", now.AddSeconds(-20));
        Row("WAITINGUSDT", "SENDING", null);
        await db.SaveChangesAsync();
        var news = scope.ServiceProvider.GetRequiredService<NewsDatabase>();

        var fresh = await news.OpenPositionCountAsync(new HashSet<string> { "OPENUSDT" }, now, CancellationToken.None);
        var unread = await news.OpenPositionCountAsync(null, now, CancellationToken.None);

        fresh.Should().Be(3, "open, just filled, and still waiting for an answer");
        unread.Should().Be(4, "without a fresh list a position is not assumed closed");
    }

    [Fact]
    public async Task News_keeps_the_row_when_the_stop_and_the_emergency_close_both_fail()
    {
        _exchange.StopError = "-1111 bad price";
        _exchange.OnPlace = request => request.ReduceOnly
            ? throw new DomainException(ErrorCodes.ExchangeUnavailable, "timeout")
            : Fill(request.ClientOrderId, request.Quantity, 100m);

        await PersistNewsAsync();

        var row = await SingleNewsRowAsync();
        row.Status.Should().Be("UNPROTECTED");
        row.OrderFilledAtUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task News_protects_an_unprotected_position_on_the_next_pass()
    {
        await AddNewsRowAsync("UNPROTECTED");
        _exchange.Positions.Add(Position(PositionSide.Long, 5m, 100m));

        await RecoverNewsAsync();

        _exchange.Stops.Should().ContainSingle();
        (await SingleNewsRowAsync()).Status.Should().Be("Filled");
    }

    [Fact]
    public async Task News_recovery_leaves_a_position_that_is_not_its_own()
    {
        await AddNewsRowAsync("UNPROTECTED");
        _exchange.Positions.Add(Position(PositionSide.Long, 5m, 110m));

        await RecoverNewsAsync();

        _exchange.Stops.Should().BeEmpty();
        _exchange.Placed.Should().BeEmpty();
        (await SingleNewsRowAsync()).ExitReason.Should().Be("flat");
    }

    [Fact]
    public async Task News_does_not_enter_after_the_operator_pressed_stop()
    {
        await PersistNewsAsync(running: false);

        _exchange.Placed.Should().BeEmpty();
    }

    // ---- Pump helpers ----

    private string PumpState => Path.Combine(_root, "artifacts", "data", "pump-shorts", "state.json");

    private bool DeskPublished() => File.Exists(Path.Combine(_root, "artifacts", "data", "pump-shorts", "desk.json"));

    private static JsonObject PumpTicket(Action<JsonObject> change)
    {
        var ticket = new JsonObject
        {
            ["Symbol"] = Coin,
            ["PumpHigh"] = 200m,
            ["Entry"] = 100m,
            ["EnteredAt"] = DateTimeOffset.UtcNow.AddMinutes(-10),
            ["ClientOrderId"] = "pump-a",
            ["Quantity"] = 10m,
            ["DisasterStop"] = 106.5m
        };
        change(ticket);
        return ticket;
    }

    private void WritePump(params JsonObject[] tickets)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PumpState)!);
        File.WriteAllText(PumpState, new JsonObject { ["Tickets"] = new JsonArray([.. tickets]) }.ToJsonString());
    }

    private static List<JsonNode> Tickets(string json) =>
        JsonNode.Parse(json)!["Tickets"]!.AsArray().Select(node => node!).ToList();

    private UnexplainedPumpWorker PumpWorker(bool enabled) =>
        new(
            _services.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IHttpClientFactory>(),
            Host(),
            Monitor(new NewsOptions { UnexplainedPump = new UnexplainedPumpOptions { Enabled = enabled } }),
            Substitute.For<INewsLanguageModel>(),
            NullLogger<UnexplainedPumpWorker>.Instance);

    /// <summary>With new shorts off the worker goes straight to the check of the open ones.</summary>
    private Task RunPumpAsync(Func<bool> done, bool enabled = false) => RunAsync(PumpWorker(enabled), done);

    private bool Added() => Tickets(File.ReadAllText(PumpState)).Single()["AddedAt"] is not null;

    private static void PendingAdd(JsonObject ticket)
    {
        ticket["RestingStop"] = 106.5m;
        ticket["AddPending"] = true;
        ticket["AddQuantity"] = 6.756m;
        ticket["AddPrice"] = 74m;
        ticket["AddSentAt"] = DateTimeOffset.UtcNow.AddMinutes(-1);
    }

    /// <summary>The short from 100 with the coin now at <paramref name="price"/>, on the account and as the last price.</summary>
    private void SetWinner(decimal price)
    {
        _market.GetLastPriceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(price);
        SetAccount([new LiveOpenPosition(Coin, "Short", 10m, 100m, price, 0m, "Futures", 9m)], ["pump-a-sl"]);
    }

    private async Task SubmitPumpAsync(DateTimeOffset? cycleStart = null)
    {
        SetAccount([], []);
        var worker = PumpWorker(enabled: true);
        var book = Activator.CreateInstance(typeof(UnexplainedPumpWorker).GetNestedType("PumpBook", BindingFlags.NonPublic)!)!;
        var now = cycleStart ?? DateTimeOffset.UtcNow;
        using var scope = _services.CreateScope();
        await InvokeAsync(
            worker,
            "SubmitAsync",
            scope.ServiceProvider,
            _exchange,
            _cache.Current,
            _services.GetRequiredService<IOptions<TradingOptions>>().Value,
            new Dictionary<string, RankedUsdtSpotSymbol>(StringComparer.OrdinalIgnoreCase) { [Coin] = Filter() },
            book,
            new UnexplainedPumpDecision(UnexplainedPumpSignals.Short, Coin, "test", 2m, 1, 200m, 100m),
            new UnexplainedPumpCheckRow(),
            now,
            now.UtcDateTime.ToString("yyyy-MM-dd"),
            CancellationToken.None);
    }

    // ---- Funding helpers ----

    private void WriteFunding(string phase, bool flipSent)
    {
        var fundingAt = DateTimeOffset.UtcNow.AddMinutes(-20);
        var ticket = new JsonObject
        {
            ["Symbol"] = Coin,
            ["Side"] = "Long",
            ["Phase"] = phase,
            ["Entry"] = 100m,
            ["Quantity"] = 10m,
            ["FundingAt"] = fundingAt,
            ["EntrySent"] = true,
            ["FlipSent"] = flipSent,
            ["OppositeEntry"] = phase == "Opposite" ? 100m : 0m,
            ["OppositeQuantity"] = phase == "Opposite" ? 10m : 0m,
            ["OppositeOpenedAt"] = phase == "Opposite" ? fundingAt.AddSeconds(1) : null,
            ["StopPlaced"] = phase == "Opposite",
            ["ClientOrderId"] = "fund-a",
            ["TickSize"] = 0.01m
        };
        Directory.CreateDirectory(Path.GetDirectoryName(FundingState)!);
        File.WriteAllText(FundingState, new JsonObject { ["Tickets"] = new JsonArray(ticket) }.ToJsonString());
    }

    private string FundingState => Path.Combine(_root, "artifacts", "data", "funding-take", "state.json");

    private Task RunFundingAsync() =>
        RunAsync(
            new FundingTakeWorker(
                _services.GetRequiredService<IServiceScopeFactory>(),
                Host(),
                Monitor(new FundingTakeOptions { Enabled = false }),
                NullLogger<FundingTakeWorker>.Instance),
            () => Tickets(File.ReadAllText(FundingState)).Single()["Closed"]?.GetValue<bool>() == true);

    // ---- News helpers ----

    private NewsLiveWorker NewsWorker() =>
        new(
            _services.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IHttpClientFactory>(),
            Host(),
            Monitor(new NewsOptions()),
            NullLogger<NewsLiveWorker>.Instance);

    private async Task PersistNewsAsync(bool running = true)
    {
        SetAccount([], []);
        using var scope = _services.CreateScope();
        var trades = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        var stored = await trades.Set<NewsTradingSession>().FirstOrDefaultAsync();
        if (stored is null)
        {
            trades.Add(stored = new NewsTradingSession());
        }

        stored.Running = running;
        await trades.SaveChangesAsync();
        var now = DateTimeOffset.UtcNow;
        var options = new NewsOptions();
        options.Ai.Enabled = false;
        var source = new NewsEvent { EventId = "event-1", PublishedAtUtc = now, DetectedAtUtc = now, PrimaryAsset = "ABC", ExpectedHorizonMinutes = 60 };
        var record = new LiveSignalRecord { Symbol = Coin, EventId = "event-1", ReferencePrice = 100m, ReferencePriceAt = now };
        var report = new NewsLiveReport
        {
            Decisions = [new NewsMarketDecision(NewsMarketSignals.LongCandidate, Coin, "test", 1, 1, 1, new StrategySignalDetail(SignalType.Buy, "test"), record, null, "event-1")]
        };
        var live = Activator.CreateInstance(
            typeof(NewsLiveWorker).GetNestedType("NewsLiveContext", BindingFlags.NonPublic)!,
            _cache.Current,
            _market,
            0m,
            (0, (DateTimeOffset?)null),
            0m,
            (decimal?)null);
        await InvokeAsync(
            NewsWorker(),
            "PersistSignalsAsync",
            trades,
            scope.ServiceProvider.GetRequiredService<NewsDatabase>(),
            new List<NewsEvent> { source },
            report,
            new NewsTradingSession { Running = true, Mode = "Live" },
            Profile(),
            _services.GetRequiredService<IRiskEngine>(),
            _exchange,
            live,
            now,
            options,
            _services.GetRequiredService<IOptions<TradingOptions>>().Value,
            _services.GetRequiredService<ReconciliationState>(),
            new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<MarketCandle>>>(),
            new Dictionary<string, NewsMarketFacts>(),
            CancellationToken.None);
    }

    private async Task AddNewsRowAsync(string status)
    {
        using var scope = _services.CreateScope();
        var trades = scope.ServiceProvider.GetRequiredService<TradingDbContext>();
        trades.NewsTradeExecutions.Add(new NewsTradeExecution
        {
            EventDedupKey = "event-1",
            Symbol = Coin,
            Side = "LONG",
            ClientOrderId = "news-a",
            EntryPrice = 100m,
            Quantity = 5m,
            StopLossPrice = 98m,
            TakeProfitPrice = 104m,
            RiskDecision = "Approved",
            OrderRequestedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-2),
            OrderFilledAtUtc = DateTimeOffset.UtcNow.AddMinutes(-2),
            Status = status
        });
        await trades.SaveChangesAsync();
    }

    private async Task RecoverNewsAsync()
    {
        using var scope = _services.CreateScope();
        await InvokeAsync(NewsWorker(), "RecoverOrdersAsync", scope.ServiceProvider, CancellationToken.None);
    }

    private async Task<NewsTradeExecution> SingleNewsRowAsync()
    {
        using var scope = _services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TradingDbContext>().NewsTradeExecutions.AsNoTracking().SingleAsync();
    }

    // ---- Shared helpers ----

    private static async Task RunAsync(BackgroundService worker, Func<bool> done)
    {
        await worker.StartAsync(CancellationToken.None);
        var until = DateTimeOffset.UtcNow.AddSeconds(20);
        var finished = false;
        while (!finished && DateTimeOffset.UtcNow < until)
        {
            await Task.Delay(50);
            try
            {
                finished = done();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The book is being swapped.
            }
        }

        await worker.StopAsync(CancellationToken.None);
        finished.Should().BeTrue("the desk must settle its ticket");
    }

    private static async Task InvokeAsync(object target, string method, params object?[] arguments)
    {
        var found = target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)found.Invoke(target, arguments)!;
    }

    private IHostEnvironment Host()
    {
        var host = Substitute.For<IHostEnvironment>();
        host.ContentRootPath.Returns(_root);
        return host;
    }

    private static IOptionsMonitor<T> Monitor<T>(T value)
    {
        var monitor = Substitute.For<IOptionsMonitor<T>>();
        monitor.CurrentValue.Returns(value);
        return monitor;
    }

    private void SetAccount(IReadOnlyList<LiveOpenPosition> positions, IReadOnlyList<string> orders) =>
        _cache.Set(new LiveAccountSnapshot
        {
            HasKeys = true,
            CanTrade = true,
            UsdtFree = 10_000m,
            FuturesUsdt = 10_000m,
            FuturesEquity = 10_000m,
            FuturesBookFresh = true,
            UpdatedAt = DateTimeOffset.UtcNow,
            OpenPositions = positions,
            OpenOrders = orders.Select(id => new LiveOpenOrder(Coin, "Buy", "STOP_MARKET", "NEW", 0m, 0m, 1m, "1", id, DateTimeOffset.UtcNow, "Futures")).ToList()
        });

    private static LiveOpenPosition Live(string side, decimal quantity, decimal entry) =>
        new(Coin, side, quantity, entry, 100m, 0m, "Futures");

    private static ExchangePosition Position(PositionSide side, decimal quantity, decimal entry) =>
        new(Coin, side, quantity, entry, 100m);

    private static ExchangeOrder Fill(string clientId, decimal quantity, decimal price) =>
        new(clientId, "77", Coin, OrderSide.Sell, OrderType.Market, OrderStatus.Filled, quantity, quantity, price, price, DateTimeOffset.UtcNow);

    private static ExchangeOrder Resting(string clientId) =>
        new(clientId, "78", Coin, OrderSide.Buy, OrderType.StopMarket, OrderStatus.New, 0m, 0m, null, null, null);

    private static RankedUsdtSpotSymbol Filter() =>
        new(Coin, "ABC", "USDT", 100_000_000m, 100m, 0m, 0.01m, 0.001m, 0.001m, 5m, 2, 3);

    private static RiskProfile Profile() => new()
    {
        Name = "News",
        RiskPerTradePercent = 1m,
        StopLossPercent = 2m,
        TakeProfitPercent = 4m,
        MaxLeverage = 3m,
        MaxPortfolioRiskPercent = 10m,
        MaxSimultaneousPositions = 5,
        AllowLive = true,
        IsActive = true
    };

    /// <summary>The order call reports 4 of 10, the next read reports the whole fill. Nothing leaves the process.</summary>
    private sealed class PartialFillHandler : HttpMessageHandler
    {
        public int Posts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = "[]";
            if (path.EndsWith("/time", StringComparison.Ordinal))
            {
                body = "{\"serverTime\":" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "}";
            }
            else if (path.EndsWith("/order", StringComparison.Ordinal))
            {
                var first = request.Method == HttpMethod.Post;
                Posts += first ? 1 : 0;
                body = "{\"symbol\":\"ABCUSDT\",\"orderId\":7,\"clientOrderId\":\"pump-a-tm\",\"side\":\"BUY\",\"type\":\"MARKET\",\"origQty\":\"10\",\"avgPrice\":\"100\",\"status\":\""
                    + (first ? "PARTIALLY_FILLED" : "FILLED") + "\",\"executedQty\":\"" + (first ? "4" : "10") + "\"}";
            }

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class OneClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FakeExchange : IExchangeConnector
    {
        public List<ExchangePosition> Positions { get; } = [];
        public List<ExchangeOrder> Orders { get; } = [];
        public Dictionary<string, OrderLookup> Lookups { get; } = new(StringComparer.Ordinal);
        public List<PlaceOrderRequest> Placed { get; } = [];
        public List<string> Stops { get; } = [];
        public Func<PlaceOrderRequest, ExchangeOrder>? OnPlace { get; set; }
        public bool PositionsFail { get; set; }
        public int PositionFailures { get; set; }
        public string? StopError { get; set; }
        public bool CancelledAll { get; private set; }

        public string Name => "fake";
        public TradingMode Mode => TradingMode.Live;

        public Task<ExchangeAccountSnapshot> GetAccountAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExchangeBalance>> GetBalancesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<SymbolFilters> GetSymbolInformationAsync(string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SymbolFilters(symbol, "ABC", "USDT", 0.01m, 0.001m, 0.001m, 5m, 2, 3));

        public Task<IReadOnlyList<ExchangeOrder>> GetOpenOrdersAsync(string? symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ExchangeOrder>>(Orders.Where(order => order.Symbol == symbol).ToList());

        public Task<IReadOnlyList<ExchangePosition>> GetOpenPositionsAsync(CancellationToken cancellationToken = default)
        {
            if (PositionsFail || PositionFailures-- > 0)
            {
                throw new DomainException(ErrorCodes.ExchangeUnavailable, "positions");
            }

            return Task.FromResult<IReadOnlyList<ExchangePosition>>(Positions.ToList());
        }

        public Task<OrderLookup> GetOrderAsync(string? clientOrderId, string? exchangeOrderId, string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult(Lookups.GetValueOrDefault(clientOrderId ?? "") ?? OrderLookup.Unavailable("not set up"));

        public Task PrepareSymbolRiskAsync(string symbol, MarginMode marginMode, int leverage, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> GetMaxIsolatedLeverageAsync(string symbol, CancellationToken cancellationToken = default) => Task.FromResult(20);

        public Task<ExchangeOrder> PlaceOrderAsync(PlaceOrderRequest request, CancellationToken cancellationToken = default)
        {
            Placed.Add(request);
            if (OnPlace is not null)
            {
                return Task.FromResult(OnPlace(request));
            }

            if (request.ReduceOnly)
            {
                Positions.RemoveAll(position => position.Symbol == request.Symbol);
            }

            return Task.FromResult(Fill(request.ClientOrderId, request.Quantity, 100m));
        }

        public Task<ProtectiveStopsResult> PlaceClosePositionStopsAsync(string symbol, OrderSide closeSide, decimal stopLossPrice, decimal takeProfitPrice, string stopClientOrderId, string takeProfitClientOrderId, CancellationToken cancellationToken = default, bool placeStop = true, bool placeTake = true, bool acceptExisting = true, bool lastPriceTrigger = false)
        {
            if (StopError is not null)
            {
                return Task.FromResult(new ProtectiveStopsResult(false, false, StopError));
            }

            Stops.Add(stopClientOrderId);
            return Task.FromResult(new ProtectiveStopsResult(true, true));
        }

        public Task CancelOrderAsync(string symbol, string? clientOrderId, string? exchangeOrderId, CancellationToken cancellationToken = default)
        {
            Orders.RemoveAll(order => order.ClientOrderId == clientOrderId);
            return Task.CompletedTask;
        }

        public Task CancelAllOrdersAsync(string symbol, CancellationToken cancellationToken = default)
        {
            CancelledAll = true;
            Orders.Clear();
            return Task.CompletedTask;
        }

        public Task SubscribeMarketDataAsync(string symbol, Timeframe timeframe, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SubscribeUserDataAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
