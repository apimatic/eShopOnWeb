using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

/// <summary>
/// Product Family (spec: components/schemas/Product-Family.yaml).
/// A container for products (plans), components, and coupons.
/// </summary>
public class MaxioProductFamily
{
    public long Id { get; set; }

    public string? Name { get; set; }

    public string? Handle { get; set; }

    public string? Description { get; set; }

    public DateTimeOffset? ArchivedAt { get; set; }
}