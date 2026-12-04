using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>Brand of a subscription plan (Maxio has no brand field). Key = plan handle.</summary>
public class PlanBrand : IAggregateRoot
{
    public string Handle { get; set; } = string.Empty;
    public int? ProductId { get; set; }
    public int CatalogBrandId { get; set; }
}

/// <summary>Claim row taken before a Maxio write so a second concurrent caller is refused by the primary key.</summary>
public class MaxioClaim : IAggregateRoot
{
    public string Key { get; set; } = string.Empty;
    public DateTime ClaimedAtUtc { get; set; }
}
