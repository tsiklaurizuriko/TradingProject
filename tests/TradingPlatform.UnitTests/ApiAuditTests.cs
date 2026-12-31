using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TradingPlatform.Api.Controllers;
using TradingPlatform.Api.Health;
using TradingPlatform.Api.Hosting;
using TradingPlatform.Api.Middleware;
using TradingPlatform.Application.Abstractions;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Trading;
using TradingPlatform.Bots;
using TradingPlatform.Domain.Bots;
using TradingPlatform.Domain.Exchanges;
using TradingPlatform.Domain.Identity;
using TradingPlatform.Domain.Orders;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Strategies;
using TradingPlatform.Domain.Trades;
using TradingPlatform.Domain.Trading;
using TradingPlatform.Infrastructure.Persistence;
using TradingPlatform.MarketData;
using TradingPlatform.Trading;
using Xunit;

namespace TradingPlatform.UnitTests;

public sealed class ApiAuditOwnershipTests
{
    [Fact]
    public async Task Dropping_a_duplicate_local_row_does_not_take_the_open_coin_from_its_bot()
    {
        var name = Guid.NewGuid().ToString();
        await using var db = AuditDb.Open(name);
        var bot = await AuditDb.SeedBotAsync(db);
        var opened = DateTimeOffset.UtcNow.AddMinutes(-30);
        db.Orders.Add(AuditDb.Entry(bot, opened));
        db.Positions.Add(AuditDb.Row(bot, opened, 0.01m, null));
        db.Positions.Add(AuditDb.Row(bot, opened.AddMinutes(1), 0.01m, null));
        await db.SaveChangesAsync();

        // The first pass collapses the duplicate, the second pass reads the claims again.
        await ReconcileAsync(db);
        (await db.Positions.CountAsync(row => row.Quantity > 0m)).Should().Be(1);
        await ReconcileAsync(db);

        var kept = await db.Positions.Where(row => row.Quantity > 0m).ToListAsync();
        kept.Should().ContainSingle("the coin is still open on Binance and this bot opened it");
        kept[0].BotId.Should().Be(bot.Id);
        kept[0].ClosedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_closed_trip_still_ends_the_claim_of_its_bot()
    {
        await using var db = AuditDb.Open(Guid.NewGuid().ToString());
        var bot = await AuditDb.SeedBotAsync(db);
        var opened = DateTimeOffset.UtcNow.AddHours(-3);
        db.Orders.Add(AuditDb.Entry(bot, opened));
        db.Positions.Add(AuditDb.Row(bot, opened, 0m, opened.AddHours(1)));
        await db.SaveChangesAsync();

        (await new TradingStore(db).GetStrategyEntryClaimsAsync(["BTCUSDT"])).Should().BeEmpty();
    }

    [Fact]
    public async Task A_booked_trade_ends_the_claim_even_when_a_stale_local_row_is_open()
    {
        await using var db = AuditDb.Open(Guid.NewGuid().ToString());
        var bot = await AuditDb.SeedBotAsync(db);
        var opened = DateTimeOffset.UtcNow.AddHours(-3);
        db.Orders.Add(AuditDb.Entry(bot, opened));
        db.Positions.Add(AuditDb.Row(bot, opened, 0.01m, null));
        db.Trades.Add(new Trade
        {
            BotId = bot.Id,
            Symbol = "BTCUSDT",
            Side = OrderSide.Buy,
            Quantity = 0.01m,
            EntryPrice = 50_000m,
            ExitPrice = 50_500m,
            OpenedAt = opened,
            ClosedAt = opened.AddHours(1)
        });
        await db.SaveChangesAsync();

        (await new TradingStore(db).GetStrategyEntryClaimsAsync(["BTCUSDT"])).Should().BeEmpty();
    }

    private static Task ReconcileAsync(TradingDbContext db)
    {
        var live = new LiveAccountCache();
        live.Set(new LiveAccountSnapshot
        {
            HasKeys = true,
            FuturesBookFresh = true,
            UpdatedAt = DateTimeOffset.UtcNow,
            ApiKeyHint = "hint",
            OpenPositions = [new LiveOpenPosition("BTCUSDT", "Long", 0.01m, 50_000m, 50_100m, 1m, "Futures")],
            OpenOrders = []
        });
        return new LiveIsolatedReconciler(
            new TradingStore(db),
            live,
            new MarketDataCache(),
            new SystemClock(),
            new CorrelationIdAccessor(),
            NullLogger<LiveIsolatedReconciler>.Instance,
            new ReconciliationState()).ReconcileAsync();
    }
}

public sealed class ApiAuditConcurrencyTests
{
    [Fact]
    public async Task A_stale_engine_save_does_not_undo_an_operator_stop()
    {
        var name = Guid.NewGuid().ToString();
        await using var seed = AuditDb.Open(name);
        var id = (await AuditDb.SeedBotAsync(seed)).Id;

        await using var engine = AuditDb.Open(name);
        var cycle = await engine.Bots.SingleAsync(row => row.Id == id);
        cycle.Status.Should().Be(BotStatus.Running);

        await using (var operatorDb = AuditDb.Open(name))
        {
            (await operatorDb.Bots.SingleAsync(row => row.Id == id)).Status = BotStatus.Stopped;
            await operatorDb.SaveChangesAsync();
        }

        cycle.LastError = "Waiting for a signal.";
        await engine.SaveChangesAsync();

        await using var check = AuditDb.Open(name);
        var stored = await check.Bots.SingleAsync(row => row.Id == id);
        stored.Status.Should().Be(BotStatus.Stopped);
        stored.LastError.Should().Be("Waiting for a signal.");
        cycle.Status.Should().Be(BotStatus.Stopped, "the running cycle must see the stop as well");
    }
}

public sealed class ApiAuditOperatorStopTests
{
    [Fact]
    public async Task Emergency_stop_finishes_after_the_browser_disconnects()
    {
        await using var db = AuditDb.Open(Guid.NewGuid().ToString());
        var lifecycle = Substitute.For<IBotLifecycleService>();
        var controller = Controller(db, lifecycle, Substitute.For<IBotEngine>());

        await controller.EmergencyStop(new CancellationToken(canceled: true));

        await lifecycle.Received(1).EmergencyStopAsync(Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
        await DesksAreOffAsync(db);
    }

    [Fact]
    public async Task Flatten_all_finishes_after_the_browser_disconnects()
    {
        await using var db = AuditDb.Open(Guid.NewGuid().ToString());
        var engine = Substitute.For<IBotEngine>();
        var controller = Controller(db, Substitute.For<IBotLifecycleService>(), engine);

        await controller.FlattenAll(new CancellationToken(canceled: true));

        await engine.Received(1).FlattenAllAsync(Arg.Any<string>(), Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
        await DesksAreOffAsync(db);
    }

    [Fact]
    public async Task Flatten_all_still_closes_positions_when_a_desk_cannot_be_stopped()
    {
        await using var db = AuditDb.Open(Guid.NewGuid().ToString());
        var engine = Substitute.For<IBotEngine>();
        engine.FlattenAllAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(new FlattenAllReport(1, 1, 0, [], []));
        var controller = Controller(db, Substitute.For<IBotLifecycleService>(), engine, await BrokenNewsAsync());

        var report = await controller.FlattenAll(CancellationToken.None);

        report.LocalPositionsClosed.Should().Be(1);
        report.Flat.Should().BeFalse("the operator must see that a desk may still trade");
        report.Failures.Should().ContainSingle();
        await PumpAndFundingAreOffAsync(db);
    }

    [Fact]
    public async Task Emergency_stop_stops_the_desks_when_the_bots_fail_and_says_so()
    {
        await using var db = AuditDb.Open(Guid.NewGuid().ToString());
        var lifecycle = Substitute.For<IBotLifecycleService>();
        lifecycle.EmergencyStopAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("database")));
        var controller = Controller(db, lifecycle, Substitute.For<IBotEngine>());

        var act = () => controller.EmergencyStop(CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
        await DesksAreOffAsync(db);
    }

    private static async Task<NewsDatabase> BrokenNewsAsync()
    {
        var closed = AuditDb.Open(Guid.NewGuid().ToString());
        await closed.DisposeAsync();
        return new NewsDatabase(closed);
    }

    private static async Task PumpAndFundingAreOffAsync(TradingDbContext db)
    {
        var store = new TradingStore(db);
        (await DeskRunSwitch.IsOnAsync(store, DeskRunSwitch.PumpKey, CancellationToken.None)).Should().BeFalse();
        (await DeskRunSwitch.IsOnAsync(store, DeskRunSwitch.FundingKey, CancellationToken.None)).Should().BeFalse();
    }

    private static async Task DesksAreOffAsync(TradingDbContext db)
    {
        var store = new TradingStore(db);
        (await DeskRunSwitch.IsOnAsync(store, DeskRunSwitch.PumpKey, CancellationToken.None)).Should().BeFalse();
        (await DeskRunSwitch.IsOnAsync(store, DeskRunSwitch.FundingKey, CancellationToken.None)).Should().BeFalse();
        (await db.NewsTradingSessions.SingleAsync()).Running.Should().BeFalse();
    }

    private static TradingBotsController Controller(TradingDbContext db, IBotLifecycleService lifecycle, IBotEngine engine, NewsDatabase? news = null) =>
        new(Substitute.For<ITradingQueryService>(), lifecycle, engine, new TradingStore(db), news ?? new NewsDatabase(db))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
}

public sealed class ApiAuditPipelineTests
{
    [Fact]
    public async Task A_client_abort_is_499_and_is_not_logged_as_a_failure()
    {
        var logger = new LevelLogger();
        var context = new DefaultHttpContext { RequestAborted = new CancellationToken(canceled: true) };

        await new ExceptionHandlingMiddleware(_ => throw new OperationCanceledException(), logger).InvokeAsync(context);

        context.Response.StatusCode.Should().Be(499);
        logger.Levels.Should().BeEmpty();
    }

    [Fact]
    public async Task A_timeout_while_the_client_waits_is_reported_and_logged()
    {
        var logger = new LevelLogger();
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await new ExceptionHandlingMiddleware(_ => throw new TaskCanceledException("HttpClient.Timeout"), logger).InvokeAsync(context);

        context.Response.StatusCode.Should().Be(503);
        logger.Levels.Should().Contain(LogLevel.Warning);
        context.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(context.Response.Body);
        body.RootElement.GetProperty("code").GetString().Should().Be("EXCHANGE_UNAVAILABLE");
        body.RootElement.GetProperty("message").GetString().Should().NotContain("HttpClient");
    }

    [Fact]
    public async Task An_unexpected_error_is_still_logged_as_an_error()
    {
        var logger = new LevelLogger();
        var context = new DefaultHttpContext();

        await new ExceptionHandlingMiddleware(_ => throw new InvalidOperationException("boom"), logger).InvokeAsync(context);

        context.Response.StatusCode.Should().Be(500);
        logger.Levels.Should().Contain(LogLevel.Error);
    }

    [Fact]
    public void Request_logging_sees_the_status_the_exception_middleware_wrote()
    {
        var program = File.ReadAllText(Path.Combine(AuditDb.RepoRoot(), "src", "TradingPlatform.Api", "Program.cs"));

        program.IndexOf("app.UseSerilogRequestLogging()", StringComparison.Ordinal)
            .Should().BeLessThan(program.IndexOf("app.UseMiddleware<ExceptionHandlingMiddleware>()", StringComparison.Ordinal));
    }

    private sealed class LevelLogger : ILogger<ExceptionHandlingMiddleware>
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Levels.Add(logLevel);
    }
}

public sealed class ApiAuditHealthTests
{
    [Fact]
    public async Task An_unreachable_database_is_unhealthy_without_connection_details()
    {
        // Port 1 on loopback refuses the connection. No real database is contacted.
        await using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=probe-user;Password=probe-secret;Timeout=1")
            .Options);

        var result = await new DatabaseHealthCheck(db).CheckHealthAsync(new HealthCheckContext());

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().NotContain("probe").And.NotContain("127.0.0.1");
        result.Exception.Should().BeNull();
    }

    [Theory]
    [InlineData(HealthStatus.Healthy, true)]
    [InlineData(HealthStatus.Unhealthy, false)]
    public async Task Database_ready_follows_the_database_check(HealthStatus database, bool expected)
    {
        var body = await HealthAsync(database, signedIn: true);

        body.GetProperty("databaseReady").GetBoolean().Should().Be(expected);
    }

    [Fact]
    public async Task Database_ready_is_false_when_the_database_was_not_checked()
    {
        var body = await HealthAsync(null, signedIn: true);

        body.GetProperty("databaseReady").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Anonymous_health_hides_coins_and_exception_text()
    {
        var anonymous = await HealthAsync(HealthStatus.Healthy, signedIn: false);
        anonymous.GetRawText().Should().NotContain("BTCUSDT").And.NotContain("socket-detail");
        anonymous.GetProperty("blockedReason").GetString().Should().NotBeNullOrWhiteSpace();
        anonymous.GetProperty("userStreamMessage").GetString().Should().NotBeNullOrWhiteSpace();

        var operatorView = await HealthAsync(HealthStatus.Healthy, signedIn: true);
        operatorView.GetProperty("blockedReason").GetString().Should().Contain("BTCUSDT");
        operatorView.GetProperty("userStreamMessage").GetString().Should().Contain("socket-detail");
    }

    private static async Task<JsonElement> HealthAsync(HealthStatus? database, bool signedIn)
    {
        var entries = new Dictionary<string, HealthReportEntry>
        {
            ["self"] = new(HealthStatus.Healthy, null, TimeSpan.Zero, null, null)
        };
        if (database is { } status)
        {
            entries[DatabaseHealthCheck.Name] = new(status, "Database.", TimeSpan.Zero, null, null);
        }

        var reconciliation = new ReconciliationState();
        reconciliation.Fail("Unknown exchange state: position BTCUSDT.", DateTimeOffset.UtcNow);
        var events = new ExchangeEventSignal();
        events.SetStatus(false, "Stream down: socket-detail. Polling only.", DateTimeOffset.UtcNow);
        var controller = new SystemController(
            new FixedHealth(new HealthReport(entries, TimeSpan.Zero)),
            Options.Create(new TradingOptions { LiveTradingEnabled = true }),
            reconciliation,
            new LiveAccountCache(),
            events)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(signedIn ? new ClaimsIdentity("test") : new ClaimsIdentity())
                }
            }
        };

        var result = (OkObjectResult)await controller.Health(CancellationToken.None);
        return JsonSerializer.SerializeToElement(result.Value);
    }

    private sealed class FixedHealth(HealthReport report) : HealthCheckService
    {
        public override Task<HealthReport> CheckHealthAsync(Func<HealthCheckRegistration, bool>? predicate, CancellationToken cancellationToken = default) =>
            Task.FromResult(report);
    }
}

/// <summary>Builds the real API container. Nothing is started and no connection is opened.</summary>
public sealed class ApiAuditCompositionTests
{
    private static readonly string[] AnonymousRoutes =
    [
        "GET api/system/health",
        "POST api/auth/change-password",
        "POST api/auth/forgot-password",
        "POST api/auth/login",
        "POST api/auth/logout",
        "POST api/auth/refresh",
        "POST api/auth/register",
        "POST api/auth/reset-password"
    ];

    [Fact]
    public async Task Every_route_is_unique_and_every_mutation_needs_an_operator()
    {
        await using var app = Build();
        var actions = app.Services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>()
            .ToList();
        var routes = actions
            .SelectMany(action => Methods(action).Select(method => (Route: $"{method} {action.AttributeRouteInfo!.Template}", Method: method, Action: action)))
            .ToList();

        routes.Should().NotBeEmpty();
        routes.Select(row => row.Route.ToLowerInvariant()).Should().OnlyHaveUniqueItems();
        routes.Where(row => row.Action.EndpointMetadata.OfType<IAllowAnonymous>().Any())
            .Select(row => row.Route)
            .Should().BeEquivalentTo(AnonymousRoutes);
        routes.Where(row => row.Method != "GET" && !AnonymousRoutes.Contains(row.Route) && !NeedsOperator(row.Action))
            .Select(row => row.Route)
            .Should().BeEmpty();
    }

    [Fact]
    public async Task Each_hosted_service_is_registered_once()
    {
        await using var app = Build();

        app.Services.GetServices<IHostedService>()
            .Select(service => service.GetType().FullName)
            .Should().OnlyHaveUniqueItems()
            .And.Contain([typeof(NewsLiveWorker).FullName, typeof(UnexplainedPumpWorker).FullName, typeof(FundingTakeWorker).FullName]);
    }

    [Fact]
    public void The_model_has_no_change_that_is_missing_from_the_migrations()
    {
        using var db = new TradingDbContext(new DbContextOptionsBuilder<TradingDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=none")
            .Options);

        db.Database.HasPendingModelChanges().Should().BeFalse();
    }

    private static WebApplication Build()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            EnvironmentName = "AuditTest",
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:TradingPlatform"] = "Host=127.0.0.1;Port=1;Database=none;Timeout=1",
            ["Jwt:SigningKey"] = new string('k', 48),
            ["Credentials:EncryptionKey"] = Convert.ToBase64String(new byte[32]),
            ["Trading:LiveTradingEnabled"] = "false"
        });
        builder.Host.UseDefaultServiceProvider(options =>
        {
            options.ValidateOnBuild = true;
            options.ValidateScopes = true;
        });
        builder.Services.AddLogging();
        builder.Services.AddSingleton(Substitute.For<Microsoft.AspNetCore.Hosting.Server.IServer>());
        builder.Services.AddTradingPlatformApi(builder.Configuration);
        builder.Services.AddControllers(options => options.Conventions.Add(new OperatorMutationsConvention()))
            .AddApplicationPart(typeof(TradingBotsController).Assembly);
        return builder.Build();
    }

    private static IEnumerable<string> Methods(ControllerActionDescriptor action) =>
        action.ActionConstraints?.OfType<HttpMethodActionConstraint>().SelectMany(row => row.HttpMethods) ?? ["ANY"];

    private static bool NeedsOperator(ControllerActionDescriptor action) =>
        action.FilterDescriptors
            .Select(row => row.Filter)
            .OfType<AuthorizeFilter>()
            .SelectMany(filter => filter.AuthorizeData ?? [])
            .Any(data => data.Policy == ApiPolicies.Operator);
}

internal static class AuditDb
{
    public static TradingDbContext Open(string name) =>
        new(new DbContextOptionsBuilder<TradingDbContext>().UseInMemoryDatabase(name).Options);

    public static async Task<Bot> SeedBotAsync(TradingDbContext db)
    {
        var user = new User { Email = "ops@localhost", NormalizedEmail = "OPS@LOCALHOST", DisplayName = "Ops", PasswordHash = "x" };
        var strategy = new Strategy { User = user, UserId = user.Id, Name = "Audit", TemplateKey = "ema_rsi_trend", IsEnabled = true };
        var version = new StrategyVersion
        {
            Strategy = strategy,
            VersionNumber = 1,
            DefinitionJson = """{"template":"ema_rsi_trend","timeframe":"15m","params":{}}""",
            Symbol = "BTCUSDT",
            Timeframe = Timeframe.FifteenMinutes
        };
        strategy.Versions.Add(version);
        var bot = new Bot
        {
            User = user,
            UserId = user.Id,
            ExchangeAccount = new ExchangeAccount { User = user, UserId = user.Id, Name = "Live", ApiKeyFingerprint = "hint" },
            StrategyVersion = version,
            StrategyVersionId = version.Id,
            Name = "BTC",
            Status = BotStatus.Running,
            Mode = TradingMode.Live,
            Symbol = "BTCUSDT",
            Timeframe = Timeframe.FifteenMinutes
        };
        db.AddRange(user, strategy, bot);
        await db.SaveChangesAsync();
        return bot;
    }

    public static Order Entry(Bot bot, DateTimeOffset at) => new()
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
        SubmittedAt = at,
        ExchangeTimestamp = at
    };

    public static Position Row(Bot bot, DateTimeOffset opened, decimal quantity, DateTimeOffset? closed) => new()
    {
        BotId = bot.Id,
        Symbol = "BTCUSDT",
        Side = PositionSide.Long,
        Quantity = quantity,
        AverageEntryPrice = 50_000m,
        CurrentPrice = 50_100m,
        OpenedAt = opened,
        ClosedAt = closed
    };

    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TradingPlatform.slnx")))
        {
            dir = dir.Parent;
        }

        // The audit builds into a temp artifacts folder, outside the repository.
        return dir?.FullName ?? SourceRoot();
    }

    private static string SourceRoot([System.Runtime.CompilerServices.CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));
}
