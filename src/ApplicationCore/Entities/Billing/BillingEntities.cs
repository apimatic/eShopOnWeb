namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>A plan created through this application: records the catalog brand it belongs to (Maxio products have no brand).
/// The primary key (Handle) doubles as the claim that stops two identical creates reaching Maxio.</summary>
public class MaxioPlan
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int BrandId { get; set; }
    public string BrandName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public int? MaxioProductId { get; set; }
    public int? DefaultPricePointId { get; set; }
}

/// <summary>Maps a shopper (JWT name) to their one Maxio customer; the key is the claim for creating it.</summary>
public class MaxioShopperCustomer
{
    public string Shopper { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
}

/// <summary>One subscription per shopper per plan; the key (Shopper, PlanHandle) is the claim for creating it.</summary>
public class MaxioSubscriptionClaim
{
    public string Shopper { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
}

/// <summary>The one product family all plans live in; the key is the claim for creating it.</summary>
public class MaxioFamilyClaim
{
    public string Key { get; set; } = string.Empty;
    public int? MaxioProductFamilyId { get; set; }
}
