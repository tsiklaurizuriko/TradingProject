using Microsoft.Extensions.DependencyInjection;
using TradingPlatform.Application.Abstractions.Exchange;
using TradingPlatform.Application.Trading;
using TradingPlatform.Domain.Trading;

namespace TradingPlatform.Bots;

/// <summary>Same live connector the desk workers already opened: first admin, live account, factory.</summary>
public static class LiveDeskConnector
{
    public static async Task<IExchangeConnector?> ResolveAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var admin = await services.GetRequiredService<ITradingStore>().GetFirstAdminAsync(cancellationToken);
        var account = await services.GetRequiredService<IExchangeCredentialStore>().GetLiveAccountAsync(admin.Id, cancellationToken);
        return account is null
            ? null
            : services.GetRequiredService<IExchangeConnectorFactory>().Create(TradingMode.Live, account.Id);
    }
}
