using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingClaims;

/// <summary>One shopper holds one subscription per plan; the composite key refuses the second claim.</summary>
public class SubscriptionClaim
{
    public string UserName { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    /// <summary>Unique token sent as the Maxio subscription reference (used to reconcile unknown outcomes).</summary>
    public string MaxioReference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>One Maxio customer per application user.</summary>
public class MaxioCustomerClaim
{
    public string UserName { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
}

/// <summary>One plan per (brand, name).</summary>
public class PlanClaim
{
    public int CatalogBrandId { get; set; }
    public string NormalizedName { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
    public int? MaxioProductId { get; set; }
}

/// <summary>One price per (plan, currency).</summary>
public class CurrencyPriceClaim
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
}
