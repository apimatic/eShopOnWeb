using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// Records that a plan has a price in a currency. The composite primary key (plan, currency) is the
/// claim against pricing the same plan twice in one currency.
/// </summary>
public class PlanCurrencyPriceLink
{
    public int MaxioProductId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; } = DateTime.UtcNow;
}
