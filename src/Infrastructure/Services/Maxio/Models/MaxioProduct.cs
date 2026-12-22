using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

/// <summary>
/// Product (spec: components/schemas/Product.yaml). In this integration a Product is a
/// subscribable Plan that belongs to a Product Family.
/// </summary>
public class MaxioProduct
{
    public long Id { get; set; }

    public string? Name { get; set; }

    public string? Handle { get; set; }

    public string? Description { get; set; }

    public long PriceInCents { get; set; }

    public int Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public long? InitialChargeInCents { get; set; }

    public long? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    public bool RequireCreditCard { get; set; }

    public bool? Taxable { get; set; }

    public DateTimeOffset? ArchivedAt { get; set; }

    public int? VersionNumber { get; set; }

    public MaxioProductFamily? ProductFamily { get; set; }
}