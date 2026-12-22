using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// A subscribable plan, as Maxio Advanced Billing models it: a <c>product</c> inside a product
/// family. One plan maps to one recurring charge on the subscription.
/// Only the fields this integration consumes are modelled; Maxio returns many more.
/// </summary>
public class MaxioPlan
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>Recurring price, in the site's currency, expressed in cents.</summary>
    [JsonPropertyName("price_in_cents")]
    public long PriceInCents { get; set; }

    /// <summary>Number of <see cref="IntervalUnit"/> between billings.</summary>
    [JsonPropertyName("interval")]
    public int Interval { get; set; }

    /// <summary>Unit of <see cref="Interval"/>: day, month or year.</summary>
    [JsonPropertyName("interval_unit")]
    public string? IntervalUnit { get; set; }

    /// <summary>
    /// True when Maxio will refuse to create a subscription to this plan without a payment
    /// method on file. The eShopOnWeb demo plans are configured so this is false.
    /// </summary>
    [JsonPropertyName("require_credit_card")]
    public bool RequireCreditCard { get; set; }

    [JsonPropertyName("taxable")]
    public bool Taxable { get; set; }

    /// <summary>Trial shape, for example "payment_expected" or "no_trial".</summary>
    [JsonPropertyName("trial_type")]
    public string? TrialType { get; set; }

    [JsonPropertyName("product_family")]
    public MaxioProductFamilyRef? ProductFamily { get; set; }
}

/// <summary>The product-family reference nested inside a plan or subscription payload.</summary>
public class MaxioProductFamilyRef
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }
}