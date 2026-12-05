using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>Claim + ownership row: which shopper holds which plan; the Maxio subscription once created.</summary>
public class SubscriptionClaim
{
    public string ShopperKey { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public Guid ClaimId { get; set; }
    public int? MaxioSubscriptionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Claim for the Maxio customer of a shopper.</summary>
public class CustomerClaim
{
    public string ShopperKey { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Claim for a plan (Maxio product) staff are creating.</summary>
public class PlanClaim
{
    public int BrandId { get; set; }
    public string NameKey { get; set; } = string.Empty;
    public int? MaxioProductId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Claim for a currency price of a plan.</summary>
public class CurrencyPriceClaim
{
    public int ProductId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
