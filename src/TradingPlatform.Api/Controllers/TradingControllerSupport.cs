using System.Security.Claims;
using TradingPlatform.Domain.Errors;
using TradingPlatform.Domain.Trading;

namespace TradingPlatform.Api.Controllers;

internal static class TradingControllerSupport
{
    public static TradingMode RequireLive(string? mode)
    {
        if (!string.Equals(mode, "Live", StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException(ErrorCodes.ValidationFailed, $"Trading mode '{mode}' is not supported. Only Live is accepted.");
        }

        return TradingMode.Live;
    }

    public static Guid UserId(ClaimsPrincipal user)
    {
        var value = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
        return Guid.TryParse(value, out var id) ? id : Guid.Empty;
    }
}
