namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the "Maxio" section.
/// </summary>
/// <remarks>
/// None of these values are hard-coded: the same build must be able to point at a different
/// Maxio site and a different catalog. Supply them through configuration (or user-secrets)
/// rather than editing this type.
/// </remarks>
public class MaxioOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Maxio";

    /// <summary>Name of the <see cref="System.Net.Http.IHttpClientFactory"/> client used for Maxio.</summary>
    public const string HttpClientName = "maxio";

    /// <summary>Maxio API key. Bound from "Maxio:ApiKey".</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain. Bound from "Maxio:Subdomain". Used to derive the API base address
    /// when <see cref="BaseUrl"/> is not set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family whose products are offered as subscription plans.
    /// Bound from "Maxio:ProductFamilyHandle".
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override for the API base address. When set it is used verbatim instead of a
    /// base address derived from <see cref="Subdomain"/>. Bound from "Maxio:BaseUrl".
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Payment collection method requested when creating a subscription, e.g. "remittance" or
    /// "invoice". Optional; defaults to <see cref="DefaultPaymentCollectionMethod"/>.
    /// </summary>
    /// <remarks>
    /// Maxio sites default to "automatic" collection, which requires a payment method to be on
    /// file before a subscription with a balance can be created. The plans offered here do not
    /// require a payment method, so a collection method that does not need one is requested
    /// explicitly. Sites whose default differs can override this.
    /// </remarks>
    public string? PaymentCollectionMethod { get; set; }

    /// <summary>Collection method used when <see cref="PaymentCollectionMethod"/> is not set.</summary>
    public const string DefaultPaymentCollectionMethod = "remittance";
}