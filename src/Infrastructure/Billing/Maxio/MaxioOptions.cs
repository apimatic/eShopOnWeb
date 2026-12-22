using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Bound from the "Maxio" configuration section (see <see cref="SectionName"/>).
/// No credential values are hard-coded here; everything comes from configuration
/// (appsettings, user-secrets, or environment) at runtime.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>
    /// Maxio API key. Sent as the username of the HTTP Basic authentication scheme
    /// (the password is the literal "x", per the Maxio OpenAPI specification).
    /// Configuration key: <c>Maxio:ApiKey</c>.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// The Maxio site subdomain, used to derive the API base URL when
    /// <see cref="BaseUrl"/> is not configured.
    /// Configuration key: <c>Maxio:Subdomain</c>.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Optional override for the API base address. When set, it is used verbatim
    /// instead of deriving one from <see cref="Subdomain"/>.
    /// Configuration key: <c>Maxio:BaseUrl</c>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Handle of the product family that contains the subscription plans
    /// (products) offered by eShopOnWeb. Plans are listed by filtering products
    /// on this family handle.
    /// Configuration key: <c>Maxio:ProductFamilyHandle</c>.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Resolves the Maxio API base URL:
    /// <see cref="BaseUrl"/> verbatim when set, otherwise
    /// https://{Subdomain}.chargify.com (the default production server from the
    /// Maxio OpenAPI specification).
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when neither BaseUrl nor Subdomain (nor ApiKey) is configured.</exception>
    public Uri ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException(
                    $"Maxio configuration '{SectionName}:{nameof(BaseUrl)}' must be an absolute http(s) URL.");
            }

            return uri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                $"Maxio is not configured. Set '{SectionName}:{nameof(BaseUrl)}' or '{SectionName}:{nameof(Subdomain)}' " +
                "(or the MAXIO_SITE_SUBDOMAIN environment variable) before using subscription billing.");
        }

        return new Uri($"https://{Subdomain}.chargify.com");
    }

    /// <summary>
    /// Validates that the credentials needed to call the Maxio API are present.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when the API key is not configured.</exception>
    public void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                $"Maxio is not configured. Set '{SectionName}:{nameof(ApiKey)}' " +
                "(or the MAXIO_API_KEY environment variable) before using subscription billing.");
        }

        // Also validates that a base URL can be derived.
        _ = ResolveBaseUrl();
    }
}