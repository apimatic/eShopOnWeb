using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration.
/// Bound from the "Maxio" configuration section. No values are stored in the repository:
/// the API key and site subdomain are supplied through environment variables
/// (MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN, MAXIO_DEFAULT_PRODUCT_FAMILY, MAXIO_ENVIRONMENT)
/// or through .NET user-secrets.
/// </summary>
public class MaxioOptions
{
    /// <summary>Name of the configuration section this options object binds to.</summary>
    public const string SectionName = "Maxio";

    /// <summary>Maxio site API key. Sent as the username of the HTTP Basic credentials.</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain (for example "acme"). The API host is derived from it as
    /// https://{Subdomain}.chargify.com unless <see cref="BaseUrl"/> overrides it.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the product family that holds the subscribable plans.
    /// Numeric Maxio ids are reassigned on re-seed, so the handle is the stable identifier.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override for the API base address. When set it is used verbatim instead of
    /// deriving https://{Subdomain}.chargify.com from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-request timeout, in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// True when the options carry enough information to reach the Maxio API at all.
    /// The integration degrades gracefully (503) rather than crashing the host when they do not.
    /// </summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey) &&
        (!string.IsNullOrWhiteSpace(Subdomain) || !string.IsNullOrWhiteSpace(BaseUrl));

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> verbatim when set, otherwise
    /// https://{Subdomain}.chargify.com.
    /// </summary>
    /// <exception cref="InvalidOperationException">The options are not configured.</exception>
    public Uri ResolveBaseUri()
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException(
                $"Maxio is not configured. Set '{SectionName}:ApiKey' and either '{SectionName}:Subdomain' or '{SectionName}:BaseUrl'.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl) && Uri.TryCreate(BaseUrl, UriKind.Absolute, out var explicitUri))
        {
            return explicitUri;
        }

        var subdomain = Subdomain!.Trim();
        if (!Uri.TryCreate($"https://{subdomain}.chargify.com", UriKind.Absolute, out var derivedUri))
        {
            throw new InvalidOperationException(
                $"Could not build a Maxio API base address from subdomain '{subdomain}'.");
        }

        return derivedUri;
    }

    /// <summary>
    /// Builds the "handle:"-prefixed product-family reference Maxio expects on endpoints that
    /// address a product family by handle. Maxio reassigns numeric ids on re-seed, so the
    /// handle — not the id — is the stable identifier.
    /// </summary>
    public string ProductFamilyReference
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            {
                throw new InvalidOperationException(
                    $"Maxio is not configured. Set '{SectionName}:ProductFamilyHandle'.");
            }

            return $"handle:{ProductFamilyHandle.Trim()}";
        }
    }
}