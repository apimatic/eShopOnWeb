using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration. Bound from the "Maxio"
/// configuration section (see also <see cref="MaxioBillingExtensions.AddMaxioBilling"/>).
/// Values are environment/site specific and must never be hard-coded; in local
/// development they are supplied through .NET user secrets or environment variables.
/// </summary>
public class MaxioOptions
{
    /// <summary>Name of the configuration section this option is bound from.</summary>
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (secret). Bound from <c>Maxio:ApiKey</c> (env: MAXIO_API_KEY).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain. Bound from <c>Maxio:Subdomain</c> (env: MAXIO_SITE_SUBDOMAIN).</summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscribable plans and components.
    /// Bound from <c>Maxio:ProductFamilyHandle</c> (env: MAXIO_DEFAULT_PRODUCT_FAMILY).
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address override. When set, it is used verbatim instead of a
    /// base address derived from <see cref="Subdomain"/>. Bound from <c>Maxio:BaseUrl</c>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Maxio hosting environment ("US" or "EU"); only used when deriving the base URL
    /// from <see cref="Subdomain"/>. Defaults to "US".
    /// </summary>
    public string Environment { get; set; } = "US";

    /// <summary>
    /// Payment collection method used when creating subscriptions ("remittance",
    /// "automatic" or "prepaid"). Defaults to "remittance" so that plans which do not
    /// require a payment method can be subscribed to without capturing a card.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>
    /// Optional handle of the plan to subscribe to when a subscription request does not
    /// name one and the configured product family does not contain exactly one plan.
    /// </summary>
    public string? DefaultProductHandle { get; set; }

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> verbatim when set, otherwise
    /// derived from <see cref="Subdomain"/> and <see cref="Environment"/>.
    /// </summary>
    /// <exception cref="BillingConfigurationException">Thrown when neither BaseUrl nor Subdomain is configured.</exception>
    public Uri ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new BillingConfigurationException(
                    $"{SectionName}:BaseUrl '{BaseUrl}' is not a valid absolute http(s) URI.");
            }

            return uri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new BillingConfigurationException(
                $"{SectionName}:BaseUrl or {SectionName}:Subdomain must be configured to call the Maxio API.");
        }

        var domain = string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase)
            ? "chargify.eu"
            : "chargify.com";

        return new Uri($"https://{Subdomain.Trim()}.{domain}");
    }
}