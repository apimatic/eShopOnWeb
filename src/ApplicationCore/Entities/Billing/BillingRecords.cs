using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>Links an eShop user to their Maxio customer. PK = UserName (also the duplicate-claim key).</summary>
public class MaxioCustomerLink
{
    public string UserName { get; set; } = string.Empty;
    public string CustomerReference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
}

/// <summary>Which eShop user owns which Maxio subscription. PK = MaxioSubscriptionId.</summary>
public class SubscriptionOwnership
{
    public int MaxioSubscriptionId { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public int CustomerId { get; set; }
}

/// <summary>Claim taken before CreateSubscription. PK = UserName + PlanHandle.</summary>
public class SubscriptionClaim
{
    public string UserName { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
}

/// <summary>Claim taken before CreateProduct. PK = BrandId + NameKey.</summary>
public class PlanClaim
{
    public int BrandId { get; set; }
    public string NameKey { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
}

/// <summary>Claim taken before CreateProductFamily. PK = BrandId.</summary>
public class FamilyClaim
{
    public int BrandId { get; set; }
}

/// <summary>In-flight lock around a currency price write. PK = ProductId + Currency.</summary>
public class CurrencyPriceClaim
{
    public int ProductId { get; set; }
    public string Currency { get; set; } = string.Empty;
}
