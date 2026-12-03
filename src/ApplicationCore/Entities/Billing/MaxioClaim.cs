using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// A claim on one billing write. The string primary key is what rejects a second identical request
/// before it reaches Maxio; the result is recorded here so the second caller can answer with it.
/// </summary>
public class MaxioClaim
{
    public const string Claiming = "Claiming";
    public const string Settled = "Settled";

    public string Key { get; set; } = string.Empty;
    public string State { get; set; } = Claiming;
    public int? ResultId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Links an eShop user (by JWT user name) to the Maxio customer that represents them.</summary>
public class MaxioCustomerLink
{
    public string UserName { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int MaxioCustomerId { get; set; }
}

/// <summary>Maps a catalog brand to the Maxio product family holding that brand's plans.</summary>
public class BrandProductFamily
{
    public int CatalogBrandId { get; set; }
    public int MaxioProductFamilyId { get; set; }
}
