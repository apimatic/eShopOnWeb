using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// Claim on (shopper, plan). The composite primary key refuses a second concurrent
/// subscribe to the same plan before Maxio is called.
/// </summary>
public class SubscriptionClaim
{
    public string CustomerReference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    /// <summary>Unique reference sent to Maxio as the subscription reference.</summary>
    public string AttemptReference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Claim on a plan (product) handle while it is being created.</summary>
public class PlanClaim
{
    public string Handle { get; set; } = string.Empty;
}

/// <summary>Claim on (price point, currency) while a currency price is being created.</summary>
public class CurrencyPriceClaim
{
    public int ProductPricePointId { get; set; }
    public string Currency { get; set; } = string.Empty;
}
