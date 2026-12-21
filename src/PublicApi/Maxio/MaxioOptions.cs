using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Options for the Maxio (Advanced Billing) integration, bound from the "Maxio" configuration section.
/// <para>
/// The four primary keys are bound exactly as follows (values must never be committed to the repository;
/// supply them via .NET user-secrets in Development or via environment variables / your secret manager elsewhere):
/// </para>
/// <list type="bullet">
/// <item><description><c>Maxio:ApiKey</c> – Maxio site API key (falls back to the MAXIO_API_KEY environment variable).</description></item>
/// <item><description><c>Maxio:Subdomain</c> – Maxio site subdomain, e.g. the one used for the sandbox site (falls back to MAXIO_SITE_SUBDOMAIN).</description></item>
/// <item><description><c>Maxio:ProductFamilyHandle</c> – handle of the product family that contains the subscription plans (falls back to MAXIO_DEFAULT_PRODUCT_FAMILY).</description></item>
/// <item><description><c>Maxio:BaseUrl</c> – optional override; when set, used verbatim as the API base address instead of deriving one from the subdomain (falls back to MAXIO_BASE_URL).</description></item>
/// </list>
/// Additional optional keys (all with safe defaults): <c>Maxio:ApiEnvironment</c> or <c>Maxio:Environment</c>
/// (US|EU, used only to derive the base URL when <c>BaseUrl</c> is not set; falls back to MAXIO_ENVIRONMENT),
/// <c>Maxio:DefaultPlanHandle</c>
/// (plan used when a subscribe request does not name one), <c>Maxio:PaymentCollectionMethod</c>
/// (automatic|remittance; defaults to remittance so sign-up works without card capture) and
/// <c>Maxio:TimeoutSeconds</c>.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio site API key used for HTTP Basic authentication (username = key, password = "X").</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain, e.g. "my-site" for https://my-site.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products (plans) are offered for subscription.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional full API base address override, e.g. https://my-site.chargify.com. Used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Maxio hosting environment ("US" or "EU"); only used to derive the base URL when BaseUrl is not set.</summary>
    public string ApiEnvironment { get; set; } = "US";

    /// <summary>Optional default plan handle used when a subscribe request does not specify one.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>
    /// Payment collection method used when creating subscriptions. Defaults to "remittance" (invoice billing)
    /// so that a subscription can be created without capturing a card. Sites billing automatically should set
    /// "automatic" and provide payment profiles through a separate flow.
    /// </summary>
    public string PaymentCollectionMethod { get; set; } = "remittance";

    /// <summary>HTTP timeout for Maxio API calls.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>True when the options contain enough information to call the Maxio API.</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey) &&
        (!string.IsNullOrWhiteSpace(BaseUrl) || !string.IsNullOrWhiteSpace(Subdomain));

    /// <summary>
    /// Resolves the API base address: the <see cref="BaseUrl"/> override when set, otherwise derived from the
    /// subdomain and environment (US: https://{subdomain}.chargify.com, EU: https://{subdomain}.ebilling.maxio.com).
    /// Returns null when neither BaseUrl nor Subdomain is configured.
    /// </summary>
    public Uri? ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl) && Uri.TryCreate(BaseUrl, UriKind.Absolute, out var overrideUri))
        {
            return overrideUri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            return null;
        }

        var host = string.Equals(ApiEnvironment, "EU", StringComparison.OrdinalIgnoreCase)
            ? "ebilling.maxio.com"
            : "chargify.com";

        return new Uri($"https://{Subdomain}.{host}");
    }
}