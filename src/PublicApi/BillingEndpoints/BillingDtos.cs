using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Claims;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int? Id, string? Handle, string? Name, string? Description, long? PriceInCents, decimal? MonthlyPrice,
    int? BrandId, string? Brand);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int? Id, string? State, string? PlanHandle, string? PlanName, bool Paid, long BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);

public record SubscribeRequest(string? PlanHandle);

public record SwitchPlanRequest(string? PlanHandle);

public record CreatePlanRequest(string? Name, decimal MonthlyPrice, int BrandId);

public record CurrencyPriceRequest(string? Currency, decimal Price);

public record NextBillingDateRequest(string? Date);

public record CurrencyPriceDto(int? Id, string? Currency, double? Price, string? FormattedPrice);

public static class BillingMapping
{
    /// <summary>The caller's identity: the user name claim of the JWT. A token without it is refused.</summary>
    public static string Caller(ClaimsPrincipal principal)
    {
        var name = principal.FindFirst(ClaimTypes.Name)?.Value ?? principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token carries no user identity");
        return name.Trim();
    }

    /// <summary>paid = the shopper owes nothing. An unknown balance is never reported as paid.</summary>
    public static SubscriptionDto ToDto(Subscription s)
    {
        if (s.BalanceInCents is not { } balance)
            throw new BillingException(502, "Maxio did not report the subscription balance");
        return new SubscriptionDto(s.Id, s.State?.Value, s.Product?.Handle, s.Product?.Name, balance == 0, balance,
            s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    public static DateOnly ParseDate(string? text, string field)
    {
        if (!DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw new BillingException(400, $"{field} must be a date formatted YYYY-MM-DD");
        return d;
    }
}
