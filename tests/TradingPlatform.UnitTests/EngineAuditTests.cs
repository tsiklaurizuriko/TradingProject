using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using TradingPlatform.Application.Abstractions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Bots;
using TradingPlatform.Domain.Exchanges;
using TradingPlatform.Domain.Identity;
using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.Orders;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Strategies;
using TradingPlatform.Domain.Trades;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Execution;
using TradingPlatform.Infrastructure.Persistence;
using TradingPlatform.MarketData;
using TradingPlatform.Risk;
using TradingPlatform.Strategies.Engine;
using TradingPlatform.Trading;
using Xunit;

namespace TradingPlatform.UnitTests;

/// <summary>A bot keeps and protects what it opened, and leaves everything else alone. No real exchange is called.</summary>
public sealed class EngineAuditTests
{
    private const decimal Mark = 50_100m;

    [Theory]
    [InlineData(OrderStatus.Uncertain)]
    [InlineData(OrderStatus.PartiallyFilled)]
    public async Task An_entry_still_being_confirmed_keeps_its_row_and_gets_its_stop(OrderStatus status)
    {
        await using var desk = await Desk.CreateAsync();
        var row = await desk.RowAsync(desk.Bot, minutesAgo: 2);
        var entry = await desk.OrderAsync(desk.Bot, status, OrderSide.Buy, minutesAgo: 2);
        desk.Show("Long", 0.01m);

        await desk.Engine().EvaluateRunningBotsAsync();
        await desk.Reconciler().ReconcileAsync();

        var open = await desk.Db.Positions.SingleAsync();
        open.Id.Should().Be(row.Id, "the row is not closed and recorded again");
        open.ClosedAt.Should().BeNull();
        open.Quantity.Should().Be(0.01m);
        desk.Connector.StopSymbols.Should().Contain("BTCUSDT");

        entry.Status = OrderStatus.Filled;
        await desk.Db.SaveChangesAsync();
        await desk.Reconciler().ReconcileAsync();

        (await desk.Db.Positions.SingleAsync()).ClosedAt.Should().BeNull("the filled entry still belongs to this bot");
    }

    [Fact]
    public async Task A_partly_filled_entry_that_expired_stays_with_the_bot_that_booked_it()
    {
        await using var desk = await Desk.CreateAsync();
        var row = await desk.RowAsync(desk.Bot, minutesAgo: 5);
        var entry = await desk.OrderAsync(desk.Bot, OrderStatus.Expired, OrderSide.Buy, minutesAgo: 5, filled: 0.004m);
        await desk.TradeAsync(desk.Bot, entry, row.OpenedAt);
        desk.Show("Long", 0.01m);

        await desk.Engine().EvaluateRunningBotsAsync();

        (await desk.Db.Positions.SingleAsync()).ClosedAt.Should().BeNull();
        desk.Connector.StopSymbols.Should().Contain("BTCUSDT");
    }

    [Fact]
    public async Task A_hand_order_that_reduces_a_bot_position_does_not_take_it_from_the_bot()
    {
        await using var desk = await Desk.CreateAsync();
        await desk.RowAsync(desk.Bot, minutesAgo: 30);
        await desk.OrderAsync(desk.Bot, OrderStatus.Filled, OrderSide.Buy, minutesAgo: 30);
        await desk.OrderAsync(desk.Bot, OrderStatus.Filled, OrderSide.Sell, minutesAgo: 5, clientId: "ios_half");
        desk.Show("Long", 0.005m);

        await desk.Engine().EvaluateRunningBotsAsync();

        (await desk.Db.Positions.SingleAsync()).ClosedAt.Should().BeNull();
        desk.Connector.StopSymbols.Should().Contain("BTCUSDT", "half of the position is still open and has no stop");
    }

    [Theory]
    [InlineData("Long", OrderSide.Buy)]
    [InlineData("Short", OrderSide.Sell)]
    public async Task A_coin_reopened_by_hand_is_left_alone(string side, OrderSide hand)
    {
        await using var desk = await Desk.CreateAsync();
        await desk.RowAsync(desk.Bot, minutesAgo: 30);
        await desk.OrderAsync(desk.Bot, OrderStatus.Filled, OrderSide.Buy, minutesAgo: 30);
        await desk.OrderAsync(desk.Bot, OrderStatus.Filled, hand, minutesAgo: 5, clientId: "web_open");
        desk.Show(side, 0.02m);

        await desk.Engine().EvaluateRunningBotsAsync();

        (await desk.Db.Positions.CountAsync(row => row.ClosedAt == null)).Should().Be(0);
        desk.Connector.StopSymbols.Should().BeEmpty();
        desk.Connector.Placed.Should().BeEmpty();
        desk.Bot.LastError.Should().Be(ExternalBook.StandDown);
    }

    [Fact]
    public async Task An_old_pump_order_does_not_outrank_a_newer_entry_that_is_not_confirmed_yet()
    {
        await using var desk = await Desk.CreateAsync();
        await desk.RowAsync(desk.Bot, minutesAgo: 2);
        await desk.OrderAsync(desk.Bot, OrderStatus.Filled, OrderSide.Sell, minutesAgo: 60 * 24 * 20, clientId: "pump-BTCUSDT-old");
        await desk.OrderAsync(desk.Bot, OrderStatus.Uncertain, OrderSide.Buy, minutesAgo: 2);
        desk.Show("Long", 0.01m);

        await desk.Engine().EvaluateRunningBotsAsync();

        (await desk.Db.Positions.SingleAsync()).ClosedAt.Should().BeNull();
        desk.Connector.StopSymbols.Should().Contain("BTCUSDT");
    }

    [Fact]
    public async Task A_row_on_the_wrong_bot_moves_to_the_bot_that_entered()
    {
        await using var desk = await Desk.CreateAsync();
        var other = await desk.BotAsync("Other");
        var row = await desk.RowAsync(other, minutesAgo: 10);
        await desk.OrderAsync(desk.Bot, OrderStatus.Filled, OrderSide.Buy, minutesAgo: 10);
        desk.Show("Long", 0.01m);

        await desk.Reconciler().ReconcileAsync();
        await desk.Reconciler().ReconcileAsync();

        var open = await desk.Db.Positions.SingleAsync();
        open.Id.Should().Be(row.Id);
        open.BotId.Should().Be(desk.Bot.Id);
        open.ClosedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_new_row_the_snapshot_does_not_show_yet_is_kept_for_its_grace()
    {
        await using var desk = await Desk.CreateAsync();
        await desk.RowAsync(desk.Bot, minutesAgo: 0);
        desk.Show("Long", 0m);

        await desk.Reconciler().ReconcileAsync();

        (await desk.Db.Positions.SingleAsync()).ClosedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_hand_position_tells_the_bot_who_holds_the_coin()
    {
        await using var desk = await Desk.CreateAsync();
        desk.Show("Long", 0.01m);

        await desk.Engine().EvaluateRunningBotsAsync();

        desk.Bot.LastError.Should().Be(ExternalBook.StandDown);
        (await desk.Db.Positions.CountAsync()).Should().Be(0);
        desk.Connector.StopSymbols.Should().BeEmpty();
        desk.Connector.Placed.Should().BeEmpty();
    }

    [Fact]
    public async Task The_position_list_names_the_bot_the_engine_still_protects()
    {
        await using var desk = await Desk.CreateAsync();
        await desk.RowAsync(desk.Bot, minutesAgo: 30);
        await desk.OrderAsync(desk.Bot, OrderStatus.Filled, OrderSide.Buy, minutesAgo: 30);
        await desk.OrderAsync(desk.Bot, OrderStatus.Filled, OrderSide.Sell, minutesAgo: 5, clientId: "ios_half");
        desk.Show("Long", 0.005m);

        var overview = await desk.Query().GetOverviewAsync();

        overview.Positions.Should().ContainSingle().Which.BotId.Should().Be(desk.Bot.Id);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task An_entry_is_sent_only_when_Binance_confirms_the_coin_is_still_flat(bool takenSinceSnapshot, bool entered)
    {
        await using var desk = await Desk.CreateAsync(alwaysBuys: true);
        desk.Show("Long", 0m);
        if (takenSinceSnapshot)
        {
            desk.Connector.ExchangePositions.Add(new ExchangePosition("BTCUSDT", PositionSide.Short, 0.02m, 50_000m, Mark));
        }

        await desk.Engine(entries: true).EvaluateRunningBotsAsync();

        desk.Connector.Placed.Any().Should().Be(entered, desk.Bot.LastError);
        desk.Connector.Prepared.Should().Be(entered ? 1 : 0, "leverage on somebody else's position is not touched");
    }

    [Fact]
    public async Task An_entry_is_not_sent_when_an_order_was_just_placed_on_the_coin()
    {
        await using var desk = await Desk.CreateAsync(alwaysBuys: true);
        desk.Show("Long", 0m);
        desk.Connector.OpenOrders.Add(new ExchangeOrder(
            "web_limit", "1", "BTCUSDT", OrderSide.Sell, OrderType.Limit, OrderStatus.New, 0.02m, 0m, 51_000m, null, DateTimeOffset.UtcNow));

        await desk.Engine(entries: true).EvaluateRunningBotsAsync();

        desk.Connector.Placed.Should().BeEmpty();
        desk.Connector.Prepared.Should().Be(0);
        desk.Bot.LastError.Should().Contain("open order");
    }

    [Fact]
    public async Task An_entry_is_not_sent_when_the_position_list_cannot_be_read()
    {
        await using var desk = await Desk.CreateAsync(alwaysBuys: true);
        desk.Show("Long", 0m);
        desk.Connector.PositionsUnreadable = true;

        await desk.Engine(entries: true).EvaluateRunningBotsAsync();

        desk.Connector.Placed.Should().BeEmpty();
        desk.Bot.LastError.Should().Contain("did not confirm");
    }

    [Fact]
    public async Task A_bot_waits_for_a_desk_that_is_entering_the_same_coin()
    {
        await using var desk = await Desk.CreateAsync(alwaysBuys: true);
        desk.Show("Long", 0m);
        var hold = await CoinEntryGate.HoldAsync("BTCUSDT", CancellationToken.None);
        var cycle = desk.Engine(entries: true).EvaluateRunningBotsAsync();
        try
        {
            await Task.WhenAny(cycle, Task.Delay(500));
            cycle.IsCompleted.Should().BeFalse("the desk still holds the coin");
            desk.Connector.Placed.Should().BeEmpty();
            desk.Connector.ExchangePositions.Add(new ExchangePosition("BTCUSDT", PositionSide.Short, 0.02m, 50_000m, Mark));
        }
        finally
        {
            hold.Dispose();
        }

        await cycle;

        desk.Connector.Placed.Should().BeEmpty("the desk opened the coin first");
    }

    [Theory]
    [InlineData(false, OrderStatus.New)]
    [InlineData(true, OrderStatus.Cancelled)]
    public async Task A_missing_stop_is_retired_only_when_the_order_list_was_read(bool read, OrderStatus expected)
    {
        await using var desk = await Desk.CreateAsync();
        await desk.RowAsync(desk.Bot, minutesAgo: 30);
        await desk.OrderAsync(desk.Bot, OrderStatus.Filled, OrderSide.Buy, minutesAgo: 30);
        var stop = await desk.OrderAsync(desk.Bot, OrderStatus.New, OrderSide.Sell, minutesAgo: 30, clientId: "stop-row", filled: 0m);
        stop.Type = OrderType.StopMarket;
        stop.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-30);
        await desk.Db.SaveChangesAsync();
        desk.Show("Long", 0.01m);
        desk.Live.Current.OpenOrdersFresh = read;

        await desk.Reconciler().ReconcileAsync();

        stop.Status.Should().Be(expected);
    }

    [Fact]
    public async Task A_partly_filled_entry_that_expired_counts_as_the_bots_claim()
    {
        await using var desk = await Desk.CreateAsync();
        await desk.OrderAsync(desk.Bot, OrderStatus.Expired, OrderSide.Buy, minutesAgo: 5, filled: 0.004m);

        var claims = await new TradingStore(desk.Db).GetStrategyEntryClaimsAsync(["BTCUSDT"]);

        claims.Should().ContainSingle().Which.BotId.Should().Be(desk.Bot.Id);
    }

    [Theory]
    [InlineData(OrderStatus.Rejected, 0)]
    [InlineData(OrderStatus.Filled, 1)]
    public async Task A_refused_desk_order_does_not_mark_the_coin(OrderStatus status, int marks)
    {
        await using var desk = await Desk.CreateAsync();
        await desk.OrderAsync(desk.Bot, status, OrderSide.Sell, minutesAgo: 5, clientId: "pump-BTCUSDT-1", filled: status == OrderStatus.Filled ? 0.01m : 0m);

        var found = await new TradingStore(desk.Db).GetOutsideBookMarksAsync(["BTCUSDT"], DateTimeOffset.UtcNow.AddDays(-1));

        found.Should().HaveCount(marks);
    }

    private sealed class Desk : IAsyncDisposable
    {
        private readonly BotCycleState _state = new();
        private readonly ReconciliationState _reconciliation = new();
        private int _sequence;

        private Desk(TradingDbContext db, Bot bot)
        {
            Db = db;
            Bot = bot;
        }

        public TradingDbContext Db { get; }
        public Bot Bot { get; }
        public LiveAccountCache Live { get; } = new();
        public StubConnector Connector { get; } = new();

        public static async Task<Desk> CreateAsync(bool alwaysBuys = false)
        {
            var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>()
                .UseInMemoryDatabase($"engine-audit-{Guid.NewGuid():N}")
                .Options);
            var user = new User { Email = "admin@localhost", NormalizedEmail = "ADMIN@LOCALHOST", DisplayName = "Admin", PasswordHash = "x" };
            var account = new ExchangeAccount { User = user, UserId = user.Id, Name = "Live", ApiKeyFingerprint = "live" };
            var risk = new RiskProfile
            {
                Name = "LOW",
                RiskPerTradePercent = 0.5m,
                StopLossPercent = 2m,
                TakeProfitPercent = 4m,
                MaxLeverage = 3m,
                AllowLive = true,
                IsActive = true
            };
            db.Users.Add(user);
            db.ExchangeAccounts.Add(account);
            db.RiskProfiles.Add(risk);
            db.Symbols.Add(new Symbol { Name = "BTCUSDT", BaseAsset = "BTC", QuoteAsset = "USDT", TickSize = 0.1m, StepSize = 0.001m, MinQuantity = 0.001m, MinNotional = 5m, QuantityPrecision = 3 });
            var bot = NewBot(db, user, account, risk, "First", alwaysBuys);
            await db.SaveChangesAsync();
            return new Desk(db, bot);
        }

        public async Task<Bot> BotAsync(string name)
        {
            var bot = NewBot(Db, Bot.User, Bot.ExchangeAccount!, Bot.RiskProfile, name);
            await Db.SaveChangesAsync();
            return bot;
        }

        public async Task<Position> RowAsync(Bot bot, int minutesAgo)
        {
            var row = new Position
            {
                Bot = bot,
                Symbol = "BTCUSDT",
                Side = PositionSide.Long,
                Quantity = 0.01m,
                AverageEntryPrice = 50_000m,
                CurrentPrice = Mark,
                StopLossPercent = 2m,
                TakeProfitPercent = 4m,
                StopLossPrice = 49_000m,
                TakeProfitPrice = 52_000m,
                OpenedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo)
            };
            Db.Positions.Add(row);
            await Db.SaveChangesAsync();
            return row;
        }

        public async Task<Order> OrderAsync(
            Bot bot,
            OrderStatus status,
            OrderSide side,
            int minutesAgo,
            string? clientId = null,
            decimal? filled = null)
        {
            var at = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo);
            var id = clientId ?? ExternalBook.BotOrderPrefix(bot.Id) + ++_sequence;
            var order = new Order
            {
                BotId = bot.Id,
                ExchangeAccountId = bot.ExchangeAccountId,
                Symbol = "BTCUSDT",
                Side = side,
                Type = OrderType.Market,
                Status = status,
                Quantity = 0.01m,
                FilledQuantity = filled ?? 0.01m,
                AverageFillPrice = 50_000m,
                ClientOrderId = id,
                IdempotencyKey = id,
                Mode = TradingMode.Live,
                CorrelationId = "test",
                SubmittedAt = at,
                ExchangeTimestamp = at
            };
            Db.Orders.Add(order);
            await Db.SaveChangesAsync();
            return order;
        }

        public async Task TradeAsync(Bot bot, Order entry, DateTimeOffset openedAt)
        {
            Db.Trades.Add(new Trade
            {
                BotId = bot.Id,
                StrategyId = bot.StrategyVersion.StrategyId,
                StrategyVersionId = bot.StrategyVersionId,
                EntryOrderId = entry.Id,
                Symbol = "BTCUSDT",
                Side = entry.Side,
                Quantity = 0.01m,
                EntryPrice = 50_000m,
                OpenedAt = openedAt,
                CorrelationId = "test"
            });
            await Db.SaveChangesAsync();
        }

        /// <summary>Binance shows this position with no stop and no take. Zero quantity means the coin is flat.</summary>
        public void Show(string side, decimal quantity) =>
            Live.Set(new LiveAccountSnapshot
            {
                HasKeys = true,
                CanTrade = true,
                FuturesBookFresh = true,
                FuturesUsdt = 10_000m,
                FuturesEquity = 10_000m,
                UsdtFree = 10_000m,
                OpenPositions = quantity > 0m
                    ? [new LiveOpenPosition("BTCUSDT", side, quantity, 50_000m, Mark, 1m, "Futures")]
                    : [],
                OpenOrders = [],
                UpdatedAt = DateTimeOffset.UtcNow
            });

        public LiveIsolatedReconciler Reconciler() =>
            new(
                new TradingStore(Db),
                Live,
                new MarketDataCache(),
                new SystemClock(),
                new CorrelationIdAccessor(),
                NullLogger<LiveIsolatedReconciler>.Instance,
                _reconciliation);

        public BotEngine Engine(bool entries = false) =>
            new(
                new TradingStore(Db),
                new StubMarket(),
                new MarketDataCache(),
                new StrategyEngine(),
                new StrategyDefinitionValidator(),
                new RiskEngine(),
                new ExchangeConnectorFactory([Connector]),
                Live,
                new NullTradingRealtimePublisher(),
                new SystemClock(),
                new CorrelationIdAccessor(),
                Microsoft.Extensions.Options.Options.Create(new TradingOptions { ProtectionRetryDelayMs = 0, LiveTradingEnabled = entries }),
                Reconciler(),
                NullLogger<BotEngine>.Instance,
                reconciliation: _reconciliation,
                cycleState: _state);

        public TradingQueryService Query() =>
            new(
                new TradingStore(Db),
                new MarketDataCache(),
                new StubMarket(),
                Live,
                new StubAccounts(),
                new StrategyEngine(),
                new StrategyDefinitionValidator(),
                Reconciler(),
                Microsoft.Extensions.Options.Options.Create(new TradingOptions()));

        public async ValueTask DisposeAsync() => await Db.DisposeAsync();

        private static Bot NewBot(TradingDbContext db, User user, ExchangeAccount account, RiskProfile risk, string name, bool alwaysBuys = false)
        {
            var strategy = new Strategy { User = user, UserId = user.Id, Name = name, IsEnabled = true };
            var version = new StrategyVersion
            {
                Strategy = strategy,
                VersionNumber = 1,
                DefinitionJson = """
                    {
                      "name": "Never",
                      "version": 1,
                      "symbol": "BTCUSDT",
                      "timeframe": "5m",
                      "entry": { "operator": "AND", "conditions": [ { "indicator": "SMA", "period": 2, "comparison": "LESS_THAN", "value": 0 } ] },
                      "exit": { "operator": "OR", "conditions": [ { "indicator": "SMA", "period": 2, "comparison": "LESS_THAN", "value": 0 } ] }
                    }
                    """.Replace("\"entry\": { \"operator\": \"AND\", \"conditions\": [ { \"indicator\": \"SMA\", \"period\": 2, \"comparison\": \"LESS_THAN\"",
                        alwaysBuys
                            ? "\"entry\": { \"operator\": \"AND\", \"conditions\": [ { \"indicator\": \"SMA\", \"period\": 2, \"comparison\": \"GREATER_THAN\""
                            : "\"entry\": { \"operator\": \"AND\", \"conditions\": [ { \"indicator\": \"SMA\", \"period\": 2, \"comparison\": \"LESS_THAN\"",
                        StringComparison.Ordinal),
                Symbol = "BTCUSDT",
                Timeframe = Timeframe.FiveMinutes
            };
            strategy.Versions.Add(version);
            var bot = new Bot
            {
                User = user,
                UserId = user.Id,
                ExchangeAccount = account,
                StrategyVersion = version,
                RiskProfile = risk,
                Name = name + " Live",
                Status = BotStatus.Running,
                Mode = TradingMode.Live,
                Symbol = "BTCUSDT",
                Timeframe = Timeframe.FiveMinutes,
                StartedAt = DateTimeOffset.UtcNow
            };
            db.Strategies.Add(strategy);
            db.Bots.Add(bot);
            return bot;
        }
    }

    private sealed class StubConnector : IExchangeConnector, ILiveExchangeConnectorFactory
    {
        public List<PlaceOrderRequest> Placed { get; } = [];
        public List<string> StopSymbols { get; } = [];
        public List<ExchangePosition> ExchangePositions { get; } = [];
        public List<ExchangeOrder> OpenOrders { get; } = [];
        public bool PositionsUnreadable { get; set; }
        public int Prepared { get; private set; }
        public string Name => "StubLive";
        public TradingMode Mode => TradingMode.Live;
        public IExchangeConnector Create(Guid? exchangeAccountId) => this;

        public Task<ExchangeAccountSnapshot> GetAccountAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ExchangeAccountSnapshot("Futures", [], true));

        public Task<IReadOnlyList<ExchangeBalance>> GetBalancesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ExchangeBalance>>([new("USDT", 1_000m, 0m)]);

        public Task<SymbolFilters> GetSymbolInformationAsync(string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SymbolFilters(symbol, "BTC", "USDT", 0.1m, 0.001m, 0.001m, 5m, 1, 3));

        public Task<IReadOnlyList<ExchangeOrder>> GetOpenOrdersAsync(string? symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ExchangeOrder>>(OpenOrders.ToList());

        public Task<OrderLookup> GetOrderAsync(string? clientOrderId, string? exchangeOrderId, string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult(OrderLookup.Unavailable("Not asked in this test."));

        public Task PrepareSymbolRiskAsync(string symbol, MarginMode marginMode, int leverage, CancellationToken cancellationToken = default)
        {
            Prepared++;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ExchangePosition>> GetOpenPositionsAsync(CancellationToken cancellationToken = default) =>
            PositionsUnreadable
                ? throw new HttpRequestException("simulated timeout")
                : Task.FromResult<IReadOnlyList<ExchangePosition>>(ExchangePositions.ToList());

        public Task<int> GetMaxIsolatedLeverageAsync(string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult(20);

        public Task<ExchangeOrder> PlaceOrderAsync(PlaceOrderRequest request, CancellationToken cancellationToken = default)
        {
            Placed.Add(request);
            throw new InvalidOperationException("No order is expected in this test.");
        }

        public Task<ProtectiveStopsResult> PlaceClosePositionStopsAsync(
            string symbol,
            OrderSide closeSide,
            decimal stopLossPrice,
            decimal takeProfitPrice,
            string stopClientOrderId,
            string takeProfitClientOrderId,
            CancellationToken cancellationToken = default,
            bool placeStop = true,
            bool placeTake = true,
            bool acceptExisting = true,
            bool lastPriceTrigger = false)
        {
            if (placeStop)
            {
                StopSymbols.Add(symbol);
            }

            return Task.FromResult(new ProtectiveStopsResult(true, true, null));
        }

        public Task CancelOrderAsync(string symbol, string? clientOrderId, string? exchangeOrderId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task CancelAllOrdersAsync(string symbol, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SubscribeMarketDataAsync(string symbol, Timeframe timeframe, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SubscribeUserDataAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubAccounts : IExchangeAccountService
    {
        public Task<ExchangeConnectionDto> GetStatusAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ExchangeConnectionDto(true, true, true, "hint", 1_000m, "test"));

        public Task<ExchangeConnectionDto> SaveLiveKeysAsync(Guid userId, string apiKey, string apiSecret, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubMarket : IPublicMarketDataClient
    {
        public Task<IReadOnlyList<MarketCandle>> GetClosedKlinesAsync(string symbol, Timeframe timeframe, int limit, CancellationToken cancellationToken = default)
        {
            var start = DateTimeOffset.UtcNow.AddMinutes(-80 * 5);
            return Task.FromResult<IReadOnlyList<MarketCandle>>(Enumerable.Range(0, 80)
                .Select(index => new MarketCandle
                {
                    Open = Mark,
                    High = Mark,
                    Low = Mark,
                    Close = Mark,
                    Volume = 10,
                    OpenTime = start.AddMinutes(index * 5),
                    CloseTime = start.AddMinutes(index * 5 + 5),
                    IsClosed = true,
                    ExchangeTimestamp = start.AddMinutes(index * 5 + 5)
                })
                .ToList());
        }

        public Task<IReadOnlyList<MarketCandle>> GetClosedKlinesRangeAsync(string symbol, Timeframe timeframe, DateTimeOffset start, DateTimeOffset end, int limit, CancellationToken cancellationToken = default) =>
            GetClosedKlinesAsync(symbol, timeframe, limit, cancellationToken);

        public Task<decimal> GetLastPriceAsync(string symbol, CancellationToken cancellationToken = default) => Task.FromResult(Mark);

        public Task<IReadOnlyDictionary<string, decimal>> GetLastPricesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, decimal>>(new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { ["BTCUSDT"] = Mark });

        public Task<IReadOnlyList<RankedUsdtSpotSymbol>> GetUsdtUniverseAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RankedUsdtSpotSymbol>>([]);

        public Task<IReadOnlyList<DiscoveredFuturesContract>> DiscoverUsdtPerpetualsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DiscoveredFuturesContract>>([]);

        public Task<IReadOnlyList<FuturesBookTicker>> GetBookTickersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<FuturesBookTicker>>([new("BTCUSDT", Mark - 0.5m, Mark + 0.5m)]);

        public Task<IReadOnlyList<FuturesPremiumIndex>> GetPremiumIndexAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<FuturesPremiumIndex>>([]);

        public Task<(decimal? Previous, decimal? Latest)> GetOpenInterestPairAsync(string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult<(decimal?, decimal?)>((null, null));

        public Task<(decimal? DayAgo, decimal? Latest)> GetOpenInterestDayAsync(string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult<(decimal?, decimal?)>((null, null));

        public Task<decimal?> GetLastFundingRateAsync(string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult<decimal?>(null);
    }
}
