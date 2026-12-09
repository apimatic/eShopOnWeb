using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A subscription plan offered by the shop. The plan is mirrored in Maxio as a product; Maxio stays the billing system of record.
/// </summary>
public class Plan : BaseEntity, IAggregateRoot
{
    public string Name { get; private set; }
    public string Handle { get; private set; }
    public int CatalogBrandId { get; private set; }
    public long PriceInCents { get; private set; }
    public string Currency { get; private set; }
    public int MaxioProductId { get; private set; }
    public int MaxioPricePointId { get; private set; }
    public bool Active { get; private set; } = true;

    public Plan(string name, string handle, int catalogBrandId, long priceInCents, string currency, int maxioProductId, int maxioPricePointId)
    {
        Name = name;
        Handle = handle;
        CatalogBrandId = catalogBrandId;
        PriceInCents = priceInCents;
        Currency = currency;
        MaxioProductId = maxioProductId;
        MaxioPricePointId = maxioPricePointId;
    }
}
