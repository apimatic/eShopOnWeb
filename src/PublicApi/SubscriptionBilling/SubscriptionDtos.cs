using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>A plan the configured Maxio product family actually offers.</summary>
public sealed record SubscriptionPlanDto
{
    public string Handle { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public decimal Price { get; init; }
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public bool RequiresPaymentMethod { get; init; }
}

/// <summary>The result of walking the provider's paged product list.</summary>
public sealed record SubscriptionPlansResult
{
    public IReadOnlyList<SubscriptionPlanDto> Plans { get; init; } = Array.Empty<SubscriptionPlanDto>();

    /// <summary>True when the page cap was reached and the list is not complete.</summary>
    public bool IsPartial { get; init; }
}

/// <summary>Provider-confirmed state of a subscription.</summary>
public sealed record SubscriptionDto
{
    public int Id { get; init; }
    public string Reference { get; init; } = string.Empty;
    public string PlanHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public decimal Price { get; init; }
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; init; }
}

/// <summary>Deterministic, namespaced references for a single eShopOnWeb identity.</summary>
public static class MaxioReferences
{
    public static string Normalize(string userKey)
    {
        var chars = userKey.Trim().ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) || ch is '@' or '.' or '_' or '-' ? ch : '-')
            .ToArray();
        return new string(chars);
    }

    public static string ForCustomer(string userKey) => $"eshopweb:customer:{Normalize(userKey)}";

    public static string ForSubscription(string userKey) => $"eshopweb:subscription:{Normalize(userKey)}";
}

/// <summary>
/// Maxio requires a first and last name. The JWT only supplies the account
/// email, so the local part is used as the first name and a neutral surname.
/// </summary>
public static class CustomerName
{
    public static string FromEmail(string email)
    {
        var localPart = email.Split('@').FirstOrDefault() ?? string.Empty;
        var cleaned = new string(localPart
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : ' ')
            .ToArray()).Trim();

        if (cleaned.Length == 0)
        {
            return "Subscriber";
        }

        return cleaned.Length > 40 ? cleaned[..40] : cleaned;
    }
}
