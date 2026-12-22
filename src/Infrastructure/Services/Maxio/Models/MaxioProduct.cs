using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

/// <summary>
/// A Maxio product (a subscribable plan) within a product family.
/// See the Maxio Advanced Billing API "Products".
/// </summary>
public class MaxioProduct
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Handle { get; set; }

    public string? Description { get; set; }

    public int PriceInCents { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public bool Taxable { get; set; }

    public bool RequireCreditCard { get; set; }

    public bool RequestCreditCard { get; set; }

    public string? TrialType { get; set; }

    public DateTimeOffset? ArchivedAt { get; set; }

    public MaxioProductFamily? ProductFamily { get; set; }
}