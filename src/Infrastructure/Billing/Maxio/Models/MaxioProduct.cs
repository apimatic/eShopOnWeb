using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;

/// <summary>
/// A Maxio product. In eShopOnWeb, products inside the configured product family
/// are the subscription plans offered to shoppers.
/// Field subset of the "Product" schema in the Maxio OpenAPI specification.
/// </summary>
public class MaxioProduct
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>The product API handle. Stable across Maxio re-seeds; used to subscribe.</summary>
    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>The product price, in integer cents.</summary>
    [JsonPropertyName("price_in_cents")]
    public int PriceInCents { get; set; }

    /// <summary>The numerical renewal interval (e.g. 1 month).</summary>
    [JsonPropertyName("interval")]
    public int Interval { get; set; }

    /// <summary>The interval unit: month or day.</summary>
    [JsonPropertyName("interval_unit")]
    public string? IntervalUnit { get; set; }

    /// <summary>The up-front (setup) charge, in integer cents, if any.</summary>
    [JsonPropertyName("initial_charge_in_cents")]
    public int? InitialChargeInCents { get; set; }

    /// <summary>The price of the trial period, in integer cents, if any.</summary>
    [JsonPropertyName("trial_price_in_cents")]
    public int? TrialPriceInCents { get; set; }

    [JsonPropertyName("trial_interval")]
    public int? TrialInterval { get; set; }

    [JsonPropertyName("trial_interval_unit")]
    public string? TrialIntervalUnit { get; set; }

    [JsonPropertyName("taxable")]
    public bool Taxable { get; set; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; set; }

    [JsonPropertyName("product_family")]
    public MaxioProductFamily? ProductFamily { get; set; }
}

/// <summary>
/// Field subset of the nested "Product Family" reference on a product,
/// per the Maxio OpenAPI specification.
/// </summary>
public class MaxioProductFamily
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }
}