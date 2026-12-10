namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>Claim rows that outlive a request; a primary-key violation rejects the second claimant.</summary>
public class SubscriptionClaim
{
    public string ShopperRef { get; set; } = string.Empty;
    public int ProductId { get; set; }
    public string Token { get; set; } = string.Empty;
    public int? SubscriptionId { get; set; }
}

public class PlanClaim
{
    public int BrandId { get; set; }
    public string NormalizedName { get; set; } = string.Empty;
}

public class BrandFamilyClaim
{
    public int BrandId { get; set; }
}

public class CurrencyPriceClaim
{
    public int ProductId { get; set; }
    public string Currency { get; set; } = string.Empty;
}

public class SubscriptionOpClaim
{
    public int SubscriptionId { get; set; }
    public string Operation { get; set; } = string.Empty;
}
