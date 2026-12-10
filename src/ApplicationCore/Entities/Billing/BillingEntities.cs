using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>Which Maxio customer belongs to which shop user (also the customer-creation claim).</summary>
public class MaxioCustomerLink
{
    public string UserName { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The catalog brand a plan belongs to (Maxio has no brand field). Also the plan-creation claim.</summary>
public class PlanBrand
{
    public string Handle { get; set; } = string.Empty;
    public int? MaxioProductId { get; set; }
    public int CatalogBrandId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Claim for pricing a plan in one extra currency.</summary>
public class PlanCurrencyPrice
{
    public int MaxioProductId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public int Price { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Claim for subscribing a user to a plan; ClaimId is sent to Maxio as the subscription reference.</summary>
public class SubscriptionClaim
{
    public string UserName { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public Guid ClaimId { get; set; }
    public int? MaxioSubscriptionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
