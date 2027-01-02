using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Abstractions.MarketData;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Positions;
using TradingPlatform.Domain.Risk;
using TradingPlatform.Domain.Trading;
using TradingPlatform.News;
using TradingPlatform.Risk;
using TradingPlatform.Trading;

namespace TradingPlatform.Bots;

/// <summary>The one add to a winning short: half the first size at 25% under the entry, with the stop moved to the entry.</summary>
public sealed partial class UnexplainedPumpWorker
{
    /// <summary>Last logged reason an add is waiting, so a check every 15 seconds does not repeat it.</summary>
    private readonly Dictionary<string, string> _addWaits = new(StringComparer.OrdinalIgnoreCase);

    private static string AddOrderId(PumpTicket ticket) => ticket.ClientOrderId + "-add";

    /// <summary>
    /// The live position is this ticket's. Around an add Binance may show the short before or after it, so both are accepted
    /// until an account read that began after the fill is in.
    /// </summary>
    private static bool OwnsPosition(PumpTicket ticket, LiveOpenPosition position, LiveAccountSnapshot account, IReadOnlyList<string?> orders)
    {
        bool Matches(decimal quantity, decimal entry) =>
            DeskOwnership.Owns(ticket.ClientOrderId, "Short", quantity, entry, position.Side, position.Quantity, position.EntryPrice, orders);

        if (Matches(ticket.Quantity, ticket.AverageEntry > 0m ? ticket.AverageEntry : ticket.Entry))
        {
            return true;
        }

        if (ticket.AddPending)
        {
            return Matches(
                ticket.Quantity + ticket.AddQuantity,
                UnexplainedPumpShort.AverageEntry(ticket.Entry, ticket.Quantity, ticket.AddPrice, ticket.AddQuantity));
        }

        return BeforeAdd(ticket, account) && Matches(ticket.Quantity, ticket.Entry);
    }

    /// <summary>The account read may have begun before the add filled.</summary>
    private static bool BeforeAdd(PumpTicket ticket, LiveAccountSnapshot account) =>
        ticket.AddedAt is { } added && (account.UpdatedAt is not { } read || read <= added + MarginSettle);

    /// <summary>
    /// Asks Binance by client id what an add with no known result did. A closed short is asked about too,
    /// because its result is read from fills that must cover the add.
    /// </summary>
    private async Task SettleAddsAsync(IExchangeConnector connector, PumpBook book, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var ticket in book.Tickets.Where(item => item.AddPending))
        {
            OrderLookup lookup;
            try
            {
                lookup = await connector.GetOrderAsync(AddOrderId(ticket), null, ticket.Symbol, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "UnexplainedPump {Symbol} add could not be read. It is checked again.", ticket.Symbol);
                continue;
            }

            var settled = now - (ticket.AddSentAt ?? ticket.EnteredAt) > EntrySettle;
            if (lookup.Order is { FilledQuantity: > 0m } fill)
            {
                if (fill.Status == OrderStatus.PartiallyFilled && !settled)
                {
                    continue;
                }

                await TakeAddAsync(connector, ticket, fill, cancellationToken);
                continue;
            }

            if (settled && (lookup.Kind == OrderLookupKind.ConfirmedAbsent || EndedWithoutFill(lookup.Order)))
            {
                ticket.AddPending = false;
                ticket.AddRefused = true;
                _logger.LogInformation("UnexplainedPump {Symbol} add did not fill. The short keeps its first size.", ticket.Symbol);
            }
        }
    }

    /// <summary>Books the add. The stop line is now the first entry; the caller or the next check moves the exchange stop there.</summary>
    private async Task TakeAddAsync(IExchangeConnector connector, PumpTicket ticket, ExchangeOrder fill, CancellationToken cancellationToken)
    {
        var price = fill.AverageFillPrice is > 0m ? fill.AverageFillPrice.Value : ticket.AddPrice;
        ticket.AverageEntry = UnexplainedPumpShort.AverageEntry(ticket.Entry, ticket.Quantity, price, fill.FilledQuantity);
        ticket.Quantity += fill.FilledQuantity;
        ticket.AddQuantity = fill.FilledQuantity;
        ticket.AddPrice = price;
        ticket.AddedAt = DateTimeOffset.UtcNow;
        ticket.AddPending = false;

        var stop = ticket.Entry;
        try
        {
            var info = await connector.GetSymbolInformationAsync(ticket.Symbol, cancellationToken);
            stop = LiveProtectivePrices.RoundToTick(stop, info.TickSize, down: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} tick size was not read. The stop uses the raw price.", ticket.Symbol);
        }

        ticket.DisasterStop = ticket.DisasterStop > 0m ? Math.Min(ticket.DisasterStop, stop) : stop;
        _logger.LogInformation(
            "UnexplainedPump {Symbol} added {Quantity} at {Price}. The short is {Total} at {Average} and its stop moves to {Stop}.",
            ticket.Symbol,
            fill.FilledQuantity,
            price,
            ticket.Quantity,
            ticket.AverageEntry,
            ticket.DisasterStop);
    }

    /// <summary>
    /// Sells the add when it is due. It raises exposure, so it needs everything a new entry needs: entries on, the desk
    /// switched on, no kill switch and a fresh reconciliation. A block sends nothing and is judged again on the next check.
    /// </summary>
    private async Task ConsiderAddAsync(
        IServiceProvider services,
        IExchangeConnector connector,
        LiveAccountSnapshot account,
        PumpBook book,
        PumpTicket ticket,
        LiveOpenPosition position,
        UnexplainedPumpOptions pump,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (ticket.AddedAt is not null || ticket.AddPending || ticket.AddRefused
            || ticket.StopExposed || ticket.RestingStop <= 0m
            || !UnexplainedPumpShort.AddDue(ticket.Entry, position.MarkPrice, pump.AddAfterPercent))
        {
            return;
        }

        // The mark can run ahead of the last price on a thin coin. The order fills at the last price.
        var price = await services.GetRequiredService<IPublicMarketDataClient>().GetLastPriceAsync(ticket.Symbol, cancellationToken);
        if (!UnexplainedPumpShort.AddDue(ticket.Entry, price, pump.AddAfterPercent))
        {
            return;
        }

        var trading = services.GetRequiredService<IOptions<TradingOptions>>().Value;
        if (!await ScanningAsync(pump, cancellationToken, services))
        {
            WaitAdd(ticket, "Pump Shorts is switched off.");
            return;
        }

        var profile = await services.GetRequiredService<ITradingStore>().GetNewsRiskAsync(cancellationToken);
        if (!profile.AllowLive)
        {
            WaitAdd(ticket, "Live orders are off in the risk profile.");
            return;
        }

        var info = await connector.GetSymbolInformationAsync(ticket.Symbol, cancellationToken);
        var quantity = UnexplainedPumpShort.AddQuantity(
            ticket.Entry, ticket.Quantity, price, pump.AddShare, info.StepSize, info.MinQuantity, info.MinNotional);
        if (quantity <= 0m)
        {
            WaitAdd(ticket, "Half the first size is under the Binance minimum.");
            return;
        }

        var (_, available, equityBlock) = NewsTradeAdapter.LiveEquity(account, now, TimeSpan.FromMinutes(2));
        if (equityBlock is not null)
        {
            WaitAdd(ticket, "The live futures balance is not fresh.");
            return;
        }

        var leverage = position.Leverage >= 1m ? position.Leverage : UnexplainedPumpShort.OrderLeverage;
        var total = ticket.Quantity + quantity;
        var bracket = await connector.GetMaintenanceBracketAsync(ticket.Symbol, total * price, cancellationToken);
        var maintenanceRate = bracket?.Rate ?? RiskEngine.DefaultMaintenanceMarginRate;
        var hold = UnexplainedPumpShort.MarginToHoldStop(
            UnexplainedPumpShort.LiquidationAfterAdd(position.LiquidationPrice, ticket.Quantity, price, quantity, leverage, maintenanceRate),
            Math.Min(ticket.RestingStop, ticket.Entry),
            total,
            maintenanceRate,
            NewsRiskBook.MinimumLiquidationSafetyBufferPercent);
        var margin = quantity * price / leverage;
        if ((margin + hold) * 1.02m > available)
        {
            WaitAdd(ticket, "Free USDT does not cover its margin.");
            return;
        }

        using var coin = await DeskEntryGate.HoldAsync(ticket.Symbol, cancellationToken);

        // Asked from Binance right before the order. A short that just closed or was cut by hand is not added to.
        var live = (await connector.GetOpenPositionsAsync(cancellationToken))
            .FirstOrDefault(item => item.Symbol.Equals(ticket.Symbol, StringComparison.OrdinalIgnoreCase) && item.Quantity > 0m);
        if (live is null || live.Side != PositionSide.Short || Math.Abs(live.Quantity - ticket.Quantity) > ticket.Quantity * 0.02m)
        {
            WaitAdd(ticket, "Binance does not show the short at its first size.");
            return;
        }

        var reconciliation = services.GetRequiredService<ReconciliationState>();
        var facts = new LiveEntryFacts(
            TradingMode.Live,
            trading.EntriesEnabled,
            trading.KillSwitchEnabled,
            reconciliation.IsFresh(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(Math.Max(1, trading.ReconciliationMaxAgeSeconds))),
            reconciliation.BlockReason is not null,
            true,
            true,
            true,
            false);
        if (LiveEntryGate.Block(facts) is { } gate)
        {
            WaitAdd(ticket, gate);
            return;
        }

        // On disk before the order goes out, so a timeout or a crash cannot send it twice or lose track of its size.
        var path = StatePath(RepoRoot.Find(_environment.ContentRootPath));
        ticket.AddQuantity = quantity;
        ticket.AddPrice = price;
        ticket.AddSentAt = DateTimeOffset.UtcNow;
        ticket.AddPending = true;
        _addWaits.Remove(ticket.ClientOrderId);
        await SaveAsync(path, book, cancellationToken);

        ExchangeOrder? fill;
        try
        {
            fill = await NewsTradeAdapter.SubmitAsync(
                connector,
                new PlaceOrderRequest(AddOrderId(ticket), ticket.Symbol, OrderSide.Sell, OrderType.Market, quantity, null, TimeSpan.FromSeconds(5)),
                facts,
                cancellationToken);
        }
        catch (DomainException ex) when (ex.Code != ErrorCodes.ExchangeUnavailable)
        {
            ticket.AddPending = false;
            ticket.AddRefused = true;
            await SaveAsync(path, book, cancellationToken);
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} add was not accepted. The short keeps its first size.", ticket.Symbol);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "UnexplainedPump {Symbol} add result is unknown. It is looked up by client id on the next check.", ticket.Symbol);
            return;
        }

        if (fill is null || EndedWithoutFill(fill))
        {
            ticket.AddPending = false;
            ticket.AddRefused = true;
            await SaveAsync(path, book, cancellationToken);
            _logger.LogWarning("UnexplainedPump {Symbol} add was not filled. The short keeps its first size.", ticket.Symbol);
            return;
        }

        if (fill.FilledQuantity <= 0m || fill.Status == OrderStatus.PartiallyFilled)
        {
            _logger.LogWarning("UnexplainedPump {Symbol} add was accepted and is not fully reported yet. It is checked again.", ticket.Symbol);
            return;
        }

        await TakeAddAsync(connector, ticket, fill, cancellationToken);
        await SaveAsync(path, book, cancellationToken);

        // The exchange stop closes the whole position, so it already covers the add. It only has to come down to the entry.
        if (ticket.RestingStop > ticket.DisasterStop)
        {
            await RestFollowStopAsync(connector, ticket, ticket.DisasterStop, price, cancellationToken);
            await SaveAsync(path, book, cancellationToken);
        }

        if (hold > 0m)
        {
            if (await connector.AddIsolatedMarginAsync(ticket.Symbol, hold, cancellationToken))
            {
                ticket.MarginAdded += hold;
                ticket.MarginAddedAt = DateTimeOffset.UtcNow;
                _logger.LogInformation("UnexplainedPump {Symbol} added {Amount} USDT margin so the stop clears liquidation after the add.", ticket.Symbol, hold);
            }
            else
            {
                _logger.LogWarning("UnexplainedPump {Symbol} margin was not accepted after the add. The next checks try again.", ticket.Symbol);
            }
        }
    }

    private void WaitAdd(PumpTicket ticket, string reason)
    {
        if (_addWaits.TryGetValue(ticket.ClientOrderId, out var last) && last == reason)
        {
            return;
        }

        _addWaits[ticket.ClientOrderId] = reason;
        _logger.LogInformation("UnexplainedPump {Symbol} add is due and waits. {Reason}", ticket.Symbol, reason);
    }
}
