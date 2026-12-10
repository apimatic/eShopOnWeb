using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Claim taken before a shopper's subscription to a plan is created at the billing provider.
/// The composite primary key refuses a second claim for the same shopper and plan.
/// </summary>
public class SubscriptionClaim
{
    public string CustomerReference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}

/// <summary>Claim taken before a plan is created for a brand; the key refuses a second plan with the same name.</summary>
public class PlanClaim
{
    public int BrandId { get; set; }
    public string NormalizedName { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}

/// <summary>Claim taken before a currency price is created for a price point.</summary>
public class CurrencyPriceClaim
{
    public int ProductPricePointId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset ClaimedAt { get; set; }
}
