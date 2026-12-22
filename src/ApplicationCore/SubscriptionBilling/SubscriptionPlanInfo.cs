using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>One available subscription plan: a product of the configured Maxio product family, with its price points.</summary>
public sealed record SubscriptionPlanInfo(
    int? ProductId,
    string Handle,
    string? Name,
    string? Description,
    IReadOnlyList<SubscriptionPlanPricePointInfo> PricePoints);