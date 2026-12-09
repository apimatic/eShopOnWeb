namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>Links a shopper (JWT name) to their Maxio customer. MaxioCustomerId is null while the claim is in flight.</summary>
public class MaxioCustomerLink
{
    public string BuyerId { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
}

/// <summary>One subscription per shopper per plan. Primary key (BuyerId, PlanHandle) is the duplicate claim.</summary>
public class MaxioSubscriptionLink
{
    public string BuyerId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string ClaimReference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public int? MaxioCustomerId { get; set; }
}

/// <summary>The Maxio product family that holds the plans of one catalog brand.</summary>
public class MaxioBrandFamily
{
    public int CatalogBrandId { get; set; }
    public int? ProductFamilyId { get; set; }
}

/// <summary>Claim on a plan handle, taken before the plan is created in Maxio.</summary>
public class MaxioPlanClaim
{
    public string Handle { get; set; } = string.Empty;
    public int CatalogBrandId { get; set; }
}

/// <summary>Claim on a (plan, currency) price, taken before the price is created in Maxio.</summary>
public class MaxioCurrencyPriceClaim
{
    public int ProductId { get; set; }
    public string Currency { get; set; } = string.Empty;
}
