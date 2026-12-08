namespace Microsoft.eShopWeb.Infrastructure.Data.Billing;

/// <summary>Links a shopper (JWT name, lower-cased) to the Maxio customer created for them. Claim row for customer creation.</summary>
public class MaxioShopperLink
{
    public string ShopperKey { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
}

/// <summary>Claim for "shopper subscribes to plan"; one per shopper and plan.</summary>
public class SubscriptionClaim
{
    public string ShopperKey { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
}

/// <summary>Brand of a plan created through this app; also the claim row for plan creation.</summary>
public class PlanBrand
{
    public string PlanKey { get; set; } = string.Empty;
    public int CatalogBrandId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public int? MaxioProductId { get; set; }
}
