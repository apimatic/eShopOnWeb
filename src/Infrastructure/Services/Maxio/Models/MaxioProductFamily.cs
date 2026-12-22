using System;

namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

/// <summary>
/// A Maxio product family — the container for the plans (products) offered
/// by this integration. See the Maxio Advanced Billing API "Product Families".
/// </summary>
public class MaxioProductFamily
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Handle { get; set; }

    public string? Description { get; set; }

    public DateTimeOffset? ArchivedAt { get; set; }
}