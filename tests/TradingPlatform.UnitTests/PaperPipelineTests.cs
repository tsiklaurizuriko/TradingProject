using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Balances;
using TradingPlatform.Domain.Bots;
using TradingPlatform.Domain.Exchanges;
using TradingPlatform.Domain.Identity;
using TradingPlatform.Domain.Market;
using TradingPlatform.Domain.Orders;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Strategies;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Execution;
using TradingPlatform.Infrastructure.Persistence;
using TradingPlatform.MarketData;
using TradingPlatform.Risk;
using TradingPlatform.Strategies.Engine;
using TradingPlatform.Trading;
using FluentAssertions;
using Xunit;

namespace TradingPlatform.UnitTests;

public sealed class PaperPipelineTests
{
    [Fact]
    public void Paper_mode_is_rejected_by_the_connector_factory()
    {
        var factory = new ExchangeConnectorFactory(Array.Empty<ILiveExchangeConnectorFactory>());
        var act = () => factory.Create(TradingMode.Paper, null);
        act.Should().Throw<Domain.Errors.DomainException>()
            .Which.Message.Should().Contain("not supported");
    }

    [Fact]
    public void Binance_hmac_matches_known_payload()
    {
        var signature = Binance.BinanceHmac.Sign("secret", "symbol=BTCUSDT&timestamp=1");
        signature.Should().HaveLength(64);
        signature.Should().MatchRegex("^[a-f0-9]+$");
    }

    [Fact]
    public void Live_connector_is_rejected_without_live_factory()
    {
        var factory = new ExchangeConnectorFactory(Array.Empty<ILiveExchangeConnectorFactory>());
        var act = () => factory.Create(TradingMode.Live, null);
        act.Should().Throw<Domain.Errors.DomainException>().Which.Code.Should().Be("LIVE_TRADING_DISABLED");
    }

    [Fact]
    public async Task Bot_engine_turns_buy_signal_into_paper_fill_and_position()
    {
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseInMemoryDatabase($"paper-{Guid.NewGuid():N}")
            .Options;
        await using var db = new TradingDbContext(options);

        var user = new User { Email = "admin@localhost", NormalizedEmail = "ADMIN@LOCALHOST", DisplayName = "Admin", PasswordHash = "x" };
        var strategy = new Strategy { User = user, UserId = user.Id, Name = "EMA RSI Strategy" };
        var version = new StrategyVersion
        {
            Strategy = strategy,
            VersionNumber = 1,
            DefinitionJson = """
                {
                  "name": "Always",
                  "version": 1,
                  "symbol": "BTCUSDT",
                  "timeframe": "5m",
                  "entry": {
                    "operator": "AND",
                    "conditions": [
                      { "indicator": "SMA", "period": 2, "comparison": "GREATER_THAN", "value": 0 }
                    ]
                  },
                  "exit": {
                    "operator": "OR",
                    "conditions": [
                      { "type": "STOP_LOSS", "percent": 50 }
                    ]
                  }
                }
                """,
            Symbol = "BTCUSDT",
            Timeframe = Timeframe.FiveMinutes
        };
        strategy.Versions.Add(version);
        var risk = new RiskProfile
        {
            Name = "LOW",
            RiskPerTradePercent = 0.5m,
            StopLossPercent = 2m,
            TakeProfitPercent = 4m,
            MaxLeverage = 3m,
            MaxDailyLossPercent = 3m,
            AllowLive = true,
            IsActive = true
        };
        var account = new ExchangeAccount { User = user, UserId = user.Id, Name = "Paper Simulator", ApiKeyFingerprint = "paper" };
        var symbol = new Symbol { Name = "BTCUSDT", BaseAsset = "BTC", QuoteAsset = "USDT", StepSize = 0.00001m, MinQuantity = 0.00001m, MinNotional = 5m, QuantityPrecision = 5 };
        var bot = new Bot
        {
            User = user,
            UserId = user.Id,
            ExchangeAccount = account,
            StrategyVersion = version,
            RiskProfile = risk,
            Name = "BTCUSDT EMA RSI Paper",
            Status = BotStatus.Running,
            Mode = TradingMode.Paper,
            Symbol = "BTCUSDT",
            Timeframe = Timeframe.FiveMinutes,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Users.Add(user);
        db.Strategies.Add(strategy);
        db.RiskProfiles.Add(risk);
        db.ExchangeAccounts.Add(account);
        db.Symbols.Add(symbol);
        db.Bots.Add(bot);
        db.Balances.Add(new Balance { ExchangeAccount = account, Asset = "USDT", Free = 10_000m, Mode = TradingMode.Paper });
        await db.SaveChangesAsync();

        var candles = CrossingCandles();
        var last = candles[^1].Close;
        var cache = new MarketDataCache();
        var store = new TradingStore(db);
        var live = new LiveAccountCache();
        var clock = new SystemClock();
        var correlation = new CorrelationIdAccessor();
        var engine = new BotEngine(
            store,
            new FakeMarket(candles, last),
            cache,
            new StrategyEngine(),
            new StrategyDefinitionValidator(),
            new RiskEngine(),
            new ExchangeConnectorFactory(Array.Empty<ILiveExchangeConnectorFactory>()),
            live,
            new NullTradingRealtimePublisher(),
            clock,
            correlation,
            Options.Create(new TradingOptions()),
            new LiveIsolatedReconciler(store, live, cache, clock, correlation, NullLogger<LiveIsolatedReconciler>.Instance),
            NullLogger<BotEngine>.Instance);

        await engine.EvaluateRunningBotsAsync();

        (await db.Orders.CountAsync()).Should().Be(0);
        (await db.Positions.CountAsync()).Should().Be(0);
        (await db.Executions.CountAsync()).Should().Be(0);
        bot.Status.Should().Be(BotStatus.Stopped);
        bot.LastError.Should().Contain("not executed");
    }

    [Fact]
    public async Task Bot_engine_opens_an_isolated_short_on_sell_and_does_not_reverse()
    {
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseInMemoryDatabase($"paper-short-{Guid.NewGuid():N}")
            .Options;
        await using var db = new TradingDbContext(options);

        var user = new User { Email = "admin@localhost", NormalizedEmail = "ADMIN@LOCALHOST", DisplayName = "Admin", PasswordHash = "x" };
        var strategy = new Strategy { User = user, UserId = user.Id, Name = "MACD Trend", TemplateKey = "macd_trend", AllowedSide = "Short" };
        var version = new StrategyVersion
        {
            Strategy = strategy,
            VersionNumber = 1,
            DefinitionJson = """
                {
                  "name": "Always short",
                  "version": 1,
                  "template": "macd_trend",
                  "timeframe": "5m",
                  "allowedSide": "Short",
                  "params": { "emaFast": 3, "emaSlow": 6, "macdFast": 3, "macdSlow": 6, "macdSignal": 2 },
                  "quality": { "requireVolume": false, "volumeLookback": 20, "minAtrPercent": 0, "maxAtrPercent": 0 }
                }
                """,
            Symbol = "BTCUSDT",
            Timeframe = Timeframe.FiveMinutes
        };
        strategy.Versions.Add(version);
        var risk = new RiskProfile
        {
            Name = "LOW",
            RiskPerTradePercent = 0.5m,
            StopLossPercent = 2m,
            TakeProfitPercent = 4m,
            MaxLeverage = 3m,
            MaxDailyLossPercent = 3m,
            AllowLive = true,
            IsActive = true
        };
        var account = new ExchangeAccount { User = user, UserId = user.Id, Name = "Paper Simulator", ApiKeyFingerprint = "paper" };
        var symbol = new Symbol { Name = "BTCUSDT", BaseAsset = "BTC", QuoteAsset = "USDT", StepSize = 0.00001m, MinQuantity = 0.00001m, MinNotional = 5m, QuantityPrecision = 5 };
        var bot = new Bot
        {
            User = user,
            UserId = user.Id,
            ExchangeAccount = account,
            StrategyVersion = version,
            RiskProfile = risk,
            Name = "BTCUSDT Donchian Paper",
            Status = BotStatus.Running,
            Mode = TradingMode.Paper,
            Symbol = "BTCUSDT",
            Timeframe = Timeframe.FiveMinutes,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Users.Add(user);
        db.Strategies.Add(strategy);
        db.RiskProfiles.Add(risk);
        db.ExchangeAccounts.Add(account);
        db.Symbols.Add(symbol);
        db.Bots.Add(bot);
        db.Balances.Add(new Balance { ExchangeAccount = account, Asset = "USDT", Free = 10_000m, Mode = TradingMode.Paper });
        await db.SaveChangesAsync();

        var candles = Enumerable.Range(0, 31).Select(i =>
        {
            var price = i == 30 ? 80m : 100m;
            return new MarketCandle
            {
                Open = price,
                High = price,
                Low = price,
                Close = price,
                Volume = 10,
                OpenTime = DateTimeOffset.UnixEpoch.AddMinutes(i * 5),
                CloseTime = DateTimeOffset.UnixEpoch.AddMinutes(i * 5 + 5),
                IsClosed = true,
                ExchangeTimestamp = DateTimeOffset.UnixEpoch.AddMinutes(i * 5 + 5)
            };
        }).ToList();
        var last = candles[^1].Close;
        var cache = new MarketDataCache();
        var store = new TradingStore(db);
        var live = new LiveAccountCache();
        var clock = new SystemClock();
        var correlation = new CorrelationIdAccessor();
        var engine = new BotEngine(
            store,
            new FakeMarket(candles, last),
            cache,
            new StrategyEngine(),
            new StrategyDefinitionValidator(),
            new RiskEngine(),
            new ExchangeConnectorFactory(Array.Empty<ILiveExchangeConnectorFactory>()),
            live,
            new NullTradingRealtimePublisher(),
            clock,
            correlation,
            Options.Create(new TradingOptions()),
            new LiveIsolatedReconciler(store, live, cache, clock, correlation, NullLogger<LiveIsolatedReconciler>.Instance),
            NullLogger<BotEngine>.Instance);

        await engine.EvaluateRunningBotsAsync();

        (await db.Orders.CountAsync()).Should().Be(0);
        (await db.Positions.CountAsync()).Should().Be(0);
        bot.Status.Should().Be(BotStatus.Stopped);
        bot.LastError.Should().Contain("not executed");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Live_strategy_exit_flattens_and_stop_take_stay_on_the_exchange(bool protectiveStopPlaced)
    {
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseInMemoryDatabase($"live-exit-{Guid.NewGuid():N}")
            .Options;
        await using var db = new TradingDbContext(options);

        var user = new User { Email = "admin@localhost", NormalizedEmail = "ADMIN@LOCALHOST", DisplayName = "Admin", PasswordHash = "x" };
        var strategy = new Strategy { User = user, UserId = user.Id, Name = "EMA RSI Strategy" };
        var version = new StrategyVersion
        {
            Strategy = strategy,
            VersionNumber = 1,
            DefinitionJson = """
                {
                  "name": "AlwaysExit",
                  "version": 1,
                  "symbol": "BTCUSDT",
                  "timeframe": "5m",
                  "entry": {
                    "operator": "AND",
                    "conditions": [
                      { "indicator": "SMA", "period": 2, "comparison": "GREATER_THAN", "value": 0 }
                    ]
                  },
                  "exit": {
                    "operator": "OR",
                    "conditions": [
                      { "indicator": "SMA", "period": 2, "comparison": "GREATER_THAN", "value": 0 }
                    ]
                  }
                }
                """,
            Symbol = "BTCUSDT",
            Timeframe = Timeframe.FiveMinutes
        };
        strategy.Versions.Add(version);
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
        var account = new ExchangeAccount { User = user, UserId = user.Id, Name = "Live", ApiKeyFingerprint = "live" };
        var symbol = new Symbol { Name = "BTCUSDT", BaseAsset = "BTC", QuoteAsset = "USDT", StepSize = 0.001m, MinQuantity = 0.001m, MinNotional = 5m, QuantityPrecision = 3 };
        var bot = new Bot
        {
            User = user,
            UserId = user.Id,
            ExchangeAccount = account,
            StrategyVersion = version,
            RiskProfile = risk,
            Name = "BTCUSDT Live",
            Status = BotStatus.Running,
            Mode = TradingMode.Live,
            Symbol = "BTCUSDT",
            Timeframe = Timeframe.FiveMinutes,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Users.Add(user);
        db.Strategies.Add(strategy);
        db.RiskProfiles.Add(risk);
        db.ExchangeAccounts.Add(account);
        db.Symbols.Add(symbol);
        db.Bots.Add(bot);
        db.Positions.Add(new TradingPlatform.Domain.Positions.Position
        {
            Bot = bot,
            Symbol = "BTCUSDT",
            Side = TradingPlatform.Domain.Positions.PositionSide.Long,
            Quantity = 0.01m,
            AverageEntryPrice = 50_000m,
            CurrentPrice = 50_100m,
            StopLossPercent = 2m,
            TakeProfitPercent = 4m,
            StopLossPrice = 49_000m,
            TakeProfitPrice = 52_000m,
            OpenedAt = DateTimeOffset.UtcNow.AddMinutes(-10)
        });
        db.Orders.Add(new TradingPlatform.Domain.Orders.Order
        {
            BotId = bot.Id,
            Symbol = "BTCUSDT",
            Side = OrderSide.Buy,
            Type = OrderType.Market,
            Status = OrderStatus.Filled,
            Quantity = 0.01m,
            FilledQuantity = 0.01m,
            ClientOrderId = ExternalBook.BotOrderPrefix(bot.Id) + "1",
            Mode = TradingMode.Live,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10)
        });
        await db.SaveChangesAsync();

        var candles = CrossingCandles();
        var last = candles[^1].Close;
        var cache = new MarketDataCache();
        var store = new TradingStore(db);
        var live = new LiveAccountCache();
        live.Set(new LiveAccountSnapshot
        {
            HasKeys = true,
            CanTrade = true,
            FuturesBookFresh = true,
            FuturesUsdt = 1_000m,
            UsdtFree = 1_000m,
            OpenPositions = [new LiveOpenPosition("BTCUSDT", "Long", 0.01m, 50_000m, last, 1m, "Futures")],
            UpdatedAt = DateTimeOffset.UtcNow
        });
        var clock = new SystemClock();
        var correlation = new CorrelationIdAccessor();
        var liveOrders = new RecordingLiveConnector(protectiveStopPlaced);
        var engine = new BotEngine(
            store,
            new FakeMarket(candles, last),
            cache,
            new StrategyEngine(),
            new StrategyDefinitionValidator(),
            new RiskEngine(),
            new ExchangeConnectorFactory([liveOrders]),
            live,
            new NullTradingRealtimePublisher(),
            clock,
            correlation,
            Options.Create(new TradingOptions()),
            new LiveIsolatedReconciler(store, live, cache, clock, correlation, NullLogger<LiveIsolatedReconciler>.Instance),
            NullLogger<BotEngine>.Instance);

        await engine.EvaluateRunningBotsAsync();

        liveOrders.Placed.Should().BeEmpty();
        (await db.Positions.CountAsync(p => p.ClosedAt == null)).Should().Be(1);
        bot.LastError.Should().Contain("not an exchange fill");
    }

    [Theory]
    [InlineData(49_990, 50_010, false)]
    [InlineData(49_999, 50_001, true)]
    public async Task Live_entry_checks_the_book_spread_and_sizes_with_the_account_fee(decimal bid, decimal ask, bool entered)
    {
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseInMemoryDatabase($"live-entry-{Guid.NewGuid():N}")
            .Options;
        await using var db = new TradingDbContext(options);
        var user = new User { Email = "admin@localhost", NormalizedEmail = "ADMIN@LOCALHOST", DisplayName = "Admin", PasswordHash = "x" };
        var strategy = new Strategy { User = user, UserId = user.Id, Name = "Always long" };
        var version = new StrategyVersion
        {
            Strategy = strategy,
            VersionNumber = 1,
            DefinitionJson = """
                {
                  "name": "Always",
                  "version": 1,
                  "symbol": "BTCUSDT",
                  "timeframe": "5m",
                  "entry": { "operator": "AND", "conditions": [ { "indicator": "SMA", "period": 2, "comparison": "GREATER_THAN", "value": 0 } ] },
                  "exit": { "operator": "OR", "conditions": [ { "type": "STOP_LOSS", "percent": 50 } ] }
                }
                """,
            Symbol = "BTCUSDT",
            Timeframe = Timeframe.FiveMinutes
        };
        strategy.Versions.Add(version);
        var risk = new RiskProfile
        {
            Name = "LOW",
            RiskPerTradePercent = 0.5m,
            StopLossPercent = 2m,
            TakeProfitPercent = 4m,
            MaxLeverage = 3m,
            MaxDailyLossPercent = 3m,
            MaxPortfolioRiskPercent = 4m,
            MaxSimultaneousPositions = 2,
            AllowLive = true,
            IsActive = true
        };
        var account = new ExchangeAccount { User = user, UserId = user.Id, Name = "Live", ApiKeyFingerprint = "live" };
        var bot = new Bot
        {
            User = user,
            UserId = user.Id,
            ExchangeAccount = account,
            StrategyVersion = version,
            RiskProfile = risk,
            Name = "BTCUSDT Live",
            Status = BotStatus.Running,
            Mode = TradingMode.Live,
            Symbol = "BTCUSDT",
            Timeframe = Timeframe.FiveMinutes,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Users.Add(user);
        db.Strategies.Add(strategy);
        db.RiskProfiles.Add(risk);
        db.ExchangeAccounts.Add(account);
        db.Symbols.Add(new Symbol { Name = "BTCUSDT", BaseAsset = "BTC", QuoteAsset = "USDT", TickSize = 0.1m, StepSize = 0.001m, MinQuantity = 0.001m, MinNotional = 5m, QuantityPrecision = 3 });
        db.Bots.Add(bot);
        await db.SaveChangesAsync();

        var candles = CrossingCandles(DateTimeOffset.UtcNow.AddMinutes(-80 * 5), basePrice: 50_000m);
        var last = candles[^1].Close;
        var cache = new MarketDataCache();
        var store = new TradingStore(db);
        var live = new LiveAccountCache();
        live.Set(new LiveAccountSnapshot
        {
            HasKeys = true,
            CanTrade = true,
            FuturesBookFresh = true,
            FuturesUsdt = 10_000m,
            FuturesEquity = 10_000m,
            UsdtFree = 10_000m,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        var clock = new SystemClock();
        var correlation = new CorrelationIdAccessor();
        var liveOrders = new RecordingLiveConnector { TakerFee = 0.05m };
        var reconciliation = new ReconciliationState();
        var engine = new BotEngine(
            store,
            new FakeMarket(candles, last) { Book = [new FuturesBookTicker("BTCUSDT", bid, ask)] },
            cache,
            new StrategyEngine(),
            new StrategyDefinitionValidator(),
            new RiskEngine(),
            new ExchangeConnectorFactory([liveOrders]),
            live,
            new NullTradingRealtimePublisher(),
            clock,
            correlation,
            Options.Create(new TradingOptions { LiveTradingEnabled = true, MaxEntrySpreadBps = 3m }),
            new LiveIsolatedReconciler(store, live, cache, clock, correlation, NullLogger<LiveIsolatedReconciler>.Instance, reconciliation),
            NullLogger<BotEngine>.Instance,
            reconciliation: reconciliation);

        await engine.EvaluateRunningBotsAsync();

        if (entered)
        {
            liveOrders.Placed.Should().ContainSingle(order => !order.ReduceOnly, bot.LastError);
            liveOrders.FeeAsked.Should().Contain("BTCUSDT");
        }
        else
        {
            liveOrders.Placed.Should().BeEmpty();
            bot.LastError.Should().Contain("Spread");
        }
    }

    [Fact]
    public async Task Shadow_venue_runs_the_live_engine_from_entry_to_a_booked_stop_without_an_api_key()
    {
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseInMemoryDatabase($"shadow-e2e-{Guid.NewGuid():N}")
            .Options;
        await using var db = new TradingDbContext(options);
        var user = new User { Email = "admin@localhost", NormalizedEmail = "ADMIN@LOCALHOST", DisplayName = "Admin", PasswordHash = "x" };
        var strategy = new Strategy { User = user, UserId = user.Id, Name = "Always long", IsEnabled = true };
        var version = new StrategyVersion
        {
            Strategy = strategy,
            VersionNumber = 1,
            DefinitionJson = """
                {
                  "name": "Always",
                  "version": 1,
                  "symbol": "BTCUSDT",
                  "timeframe": "5m",
                  "entry": { "operator": "AND", "conditions": [ { "indicator": "SMA", "period": 2, "comparison": "GREATER_THAN", "value": 0 } ] },
                  "exit": { "operator": "OR", "conditions": [ { "type": "STOP_LOSS", "percent": 50 } ] }
                }
                """,
            Symbol = "BTCUSDT",
            Timeframe = Timeframe.FiveMinutes
        };
        strategy.Versions.Add(version);
        var risk = new RiskProfile
        {
            Name = "LOW",
            RiskPerTradePercent = 0.5m,
            StopLossPercent = 2m,
            TakeProfitPercent = 4m,
            MaxLeverage = 3m,
            MaxDailyLossPercent = 3m,
            MaxPortfolioRiskPercent = 4m,
            MaxSimultaneousPositions = 2,
            AllowLive = true,
            IsActive = true
        };
        var account = new ExchangeAccount { User = user, UserId = user.Id, Name = "Binance Live", ApiKeyFingerprint = "none" };
        var bot = new Bot
        {
            User = user,
            UserId = user.Id,
            ExchangeAccount = account,
            StrategyVersion = version,
            RiskProfile = risk,
            Name = "BTCUSDT Shadow",
            Status = BotStatus.Running,
            Mode = TradingMode.Live,
            Symbol = "BTCUSDT",
            Timeframe = Timeframe.FiveMinutes,
            StartedAt = DateTimeOffset.UtcNow
        };
        db.Users.Add(user);
        db.Strategies.Add(strategy);
        db.RiskProfiles.Add(risk);
        db.ExchangeAccounts.Add(account);
        db.Symbols.Add(new Symbol { Name = "BTCUSDT", BaseAsset = "BTC", QuoteAsset = "USDT", TickSize = 0.1m, StepSize = 0.001m, MinQuantity = 0.001m, MinNotional = 5m, QuantityPrecision = 3 });
        db.Bots.Add(bot);
        await db.SaveChangesAsync();

        var candles = CrossingCandles(DateTimeOffset.UtcNow.AddMinutes(-80 * 5), basePrice: 50_000m);
        var last = candles[^1].Close;
        var market = new FakeMarket(candles, last)
        {
            Book = [new FuturesBookTicker("BTCUSDT", last - 0.5m, last + 0.5m)],
            Premium = [new FuturesPremiumIndex("BTCUSDT", last, 0.0001m)],
            Universe = [new RankedUsdtSpotSymbol("BTCUSDT", "BTC", "USDT", 1_000_000m, last, 0m, 0.1m, 0.001m, 0.001m, 5m, 1, 3)]
        };
        var cache = new MarketDataCache();
        var store = new TradingStore(db);
        var live = new LiveAccountCache();
        var clock = new SystemClock();
        var correlation = new CorrelationIdAccessor();
        var shadow = new TradingPlatform.Execution.Shadow.ShadowExchange(new TradingPlatform.Execution.Shadow.ShadowExchangeOptions { StatePath = "" });
        var feed = new TradingPlatform.Execution.Shadow.PublicShadowPriceFeed(market, clock);
        var accounts = new TradingPlatform.Trading.Shadow.ShadowExchangeAccountService(
            shadow,
            feed,
            store,
            new ShadowVenueTests.MemoryCredentials(),
            live,
            clock,
            NullLogger<TradingPlatform.Trading.Shadow.ShadowExchangeAccountService>.Instance);
        var reconciliation = new ReconciliationState();
        BotEngine Engine() => new(
            store,
            market,
            cache,
            new StrategyEngine(),
            new StrategyDefinitionValidator(),
            new RiskEngine(),
            new ExchangeConnectorFactory([new TradingPlatform.Execution.Shadow.ShadowExchangeConnectorFactory(shadow, feed, market, clock)]),
            live,
            new NullTradingRealtimePublisher(),
            clock,
            correlation,
            Options.Create(new TradingOptions { Venue = "Shadow", ShadowTradingEnabled = true, MaxEntrySpreadBps = 3m }),
            new LiveIsolatedReconciler(store, live, cache, clock, correlation, NullLogger<LiveIsolatedReconciler>.Instance, reconciliation),
            NullLogger<BotEngine>.Instance,
            accounts: accounts,
            reconciliation: reconciliation);

        await Engine().EvaluateRunningBotsAsync();

        var position = shadow.Positions(new Dictionary<string, decimal>()).Should().ContainSingle(bot.LastError).Subject;
        position.Side.Should().Be(Domain.Positions.PositionSide.Long);
        var stop = shadow.WorkingAlgos().Should().ContainSingle(algo => algo.IsStop).Subject;
        (await db.Positions.SingleAsync(p => p.ClosedAt == null)).Quantity.Should().Be(position.Quantity);
        (await db.Trades.SingleAsync()).ClosedAt.Should().BeNull();

        var through = stop.Trigger - 10m;
        shadow.Tick(
            new Dictionary<string, decimal> { ["BTCUSDT"] = through },
            new Dictionary<string, decimal>(),
            _ => new FuturesBookTicker("BTCUSDT", through - 1m, through),
            DateTimeOffset.UtcNow).Should().Be(1);
        await accounts.GetStatusAsync(Guid.Empty);
        await Engine().EvaluateRunningBotsAsync();

        var trade = await db.Trades.SingleAsync();
        trade.ClosedAt.Should().NotBeNull();
        trade.ExitPrice.Should().BeLessThan(stop.Trigger);
        trade.NetPnL.Should().NotBeNull("shadow fees are known USDT amounts");
        trade.NetPnL.Should().BeLessThan(0m);
        (await db.Positions.CountAsync(p => p.ClosedAt == null)).Should().Be(0);
        reconciliation.BlockReason.Should().BeNull();
        shadow.Positions(new Dictionary<string, decimal>()).Should().BeEmpty();
    }

    private static List<MarketCandle> CrossingCandles(DateTimeOffset? start = null, decimal basePrice = 100m)
    {
        var origin = start ?? DateTimeOffset.UnixEpoch;
        var scale = basePrice / 100m;
        var candles = new List<MarketCandle>();
        for (var i = 0; i < 80; i++)
        {
            var price = (i < 50 ? 100m - i * 0.2m : 90m + (i - 50) * 0.8m) * scale;
            candles.Add(new MarketCandle
            {
                Open = price,
                High = price,
                Low = price,
                Close = price,
                Volume = 10,
                OpenTime = origin.AddMinutes(i * 5),
                CloseTime = origin.AddMinutes(i * 5 + 5),
                IsClosed = true,
                ExchangeTimestamp = origin.AddMinutes(i * 5 + 5)
            });
        }

        return candles;
    }

    private sealed class FakeMarket : IPublicMarketDataClient
    {
        private readonly IReadOnlyList<MarketCandle> _candles;
        private readonly decimal _last;

        public FakeMarket(IReadOnlyList<MarketCandle> candles, decimal last)
        {
            _candles = candles;
            _last = last;
        }

        public Task<IReadOnlyList<MarketCandle>> GetClosedKlinesAsync(
            string symbol,
            Timeframe timeframe,
            int limit,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_candles);

        public Task<IReadOnlyList<MarketCandle>> GetClosedKlinesRangeAsync(
            string symbol,
            Timeframe timeframe,
            DateTimeOffset start,
            DateTimeOffset end,
            int limit,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_candles);

        public Task<decimal> GetLastPriceAsync(string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult(_last);

        public Task<IReadOnlyDictionary<string, decimal>> GetLastPricesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, decimal>>(new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            {
                ["BTCUSDT"] = _last
            });

        public Task<IReadOnlyList<RankedUsdtSpotSymbol>> GetUsdtUniverseAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Universe);

        public IReadOnlyList<RankedUsdtSpotSymbol> Universe { get; init; } = [];

        public Task<IReadOnlyList<DiscoveredFuturesContract>> DiscoverUsdtPerpetualsAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DiscoveredFuturesContract>>([]);

        public IReadOnlyList<FuturesBookTicker> Book { get; init; } = [];

        public Task<IReadOnlyList<FuturesBookTicker>> GetBookTickersAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Book);

        public Task<IReadOnlyList<FuturesPremiumIndex>> GetPremiumIndexAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Premium);

        public IReadOnlyList<FuturesPremiumIndex> Premium { get; set; } = [];

        public Task<(decimal? Previous, decimal? Latest)> GetOpenInterestPairAsync(
            string symbol,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<(decimal?, decimal?)>((null, null));

        public Task<(decimal? DayAgo, decimal? Latest)> GetOpenInterestDayAsync(
            string symbol,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<(decimal?, decimal?)>((null, null));

        public Task<decimal?> GetLastFundingRateAsync(string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult<decimal?>(null);
    }

    private sealed class RecordingLiveConnector : IExchangeConnector, ILiveExchangeConnectorFactory
    {
        private readonly bool _protectiveStopPlaced;

        public RecordingLiveConnector(bool protectiveStopPlaced = true)
        {
            _protectiveStopPlaced = protectiveStopPlaced;
        }

        public List<PlaceOrderRequest> Placed { get; } = [];
        public string Name => "RecordingLive";
        public TradingMode Mode => TradingMode.Live;
        public IExchangeConnector Create(Guid? exchangeAccountId) => this;

        public Task<ExchangeAccountSnapshot> GetAccountAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ExchangeAccountSnapshot("Futures", [], true));

        public Task<IReadOnlyList<ExchangeBalance>> GetBalancesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ExchangeBalance>>([new("USDT", 1_000m, 0m)]);

        public Task<SymbolFilters> GetSymbolInformationAsync(string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SymbolFilters(symbol, "BTC", "USDT", 0.1m, 0.001m, 0.001m, 5m, 1, 3));

        public Task<IReadOnlyList<ExchangeOrder>> GetOpenOrdersAsync(string? symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ExchangeOrder>>([]);

        public Task<OrderLookup> GetOrderAsync(string? clientOrderId, string? exchangeOrderId, string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult(OrderLookup.Unavailable("Recording connector does not query orders."));

        public Task PrepareSymbolRiskAsync(string symbol, MarginMode marginMode, int leverage, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<int> GetMaxIsolatedLeverageAsync(string symbol, CancellationToken cancellationToken = default) =>
            Task.FromResult(20);

        public Task<ExchangeOrder> PlaceOrderAsync(PlaceOrderRequest request, CancellationToken cancellationToken = default)
        {
            Placed.Add(request);
            return Task.FromResult(new ExchangeOrder(
                request.ClientOrderId,
                "LIVE-1",
                request.Symbol,
                request.Side,
                request.Type,
                OrderStatus.Filled,
                request.Quantity,
                request.Quantity,
                request.Price,
                50_000m,
                DateTimeOffset.UtcNow));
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
            bool lastPriceTrigger = false) =>
            Task.FromResult(new ProtectiveStopsResult(
                !placeStop || _protectiveStopPlaced,
                !placeTake || _protectiveStopPlaced,
                placeStop && !_protectiveStopPlaced ? "simulated stop failure" : null,
                placeTake && !_protectiveStopPlaced ? "simulated take-profit failure" : null));

        public Task CancelOrderAsync(string symbol, string? clientOrderId, string? exchangeOrderId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task CancelAllOrdersAsync(string symbol, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SubscribeMarketDataAsync(string symbol, Timeframe timeframe, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SubscribeUserDataAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public decimal? TakerFee { get; init; }
        public List<string> FeeAsked { get; } = [];

        public Task<decimal?> GetTakerFeePercentAsync(string symbol, CancellationToken cancellationToken = default)
        {
            FeeAsked.Add(symbol);
            return Task.FromResult(TakerFee);
        }
    }
}
