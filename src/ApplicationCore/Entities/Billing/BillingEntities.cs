using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>Shopper (JWT name) to Maxio customer. PK = BuyerId, so it doubles as the create-customer claim.</summary>
public class MaxioCustomerLink
{
    public string BuyerId { get; set; } = string.Empty;
    public int MaxioCustomerId { get; set; }
}

/// <summary>A plan this shop offers (Maxio product + the catalog brand it belongs to). PK = Handle.</summary>
public class BillingPlan
{
    public string Handle { get; set; } = string.Empty;
    public int? ProductId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int CatalogBrandId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Ownership of a Maxio subscription this app created.</summary>
public class PlanSubscription
{
    public int MaxioSubscriptionId { get; set; }
    public string BuyerId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One subscription per shopper per plan; taken before Maxio is called.</summary>
public class PlanSubscriptionClaim
{
    public string BuyerId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
}
