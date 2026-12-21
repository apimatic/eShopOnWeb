using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Bound from the "Maxio" configuration section. Values may come from user-secrets,
/// appsettings, or the MAXIO_* environment variables (which <c>Program.cs</c> maps
/// onto these configuration keys). No values are hard-coded here.
/// </summary>
public class MaxioOptions
{
    /// <summary>Name of the configuration section this options class binds to.</summary>
    public const string SectionName = "Maxio";

    /// <summary>
    /// Maxio API key. Sent as the username of the HTTP Basic auth scheme
    /// (the password is always "x", per the Maxio OpenAPI specification's
    /// <c>BasicAuth</c> security scheme).
    /// Environment variable: <c>MAXIO_API_KEY</c>.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// The subdomain of the Maxio site (e.g. "acme-sandbox"). Used to derive the API
    /// base URL when <see cref="BaseUrl"/> is not set.
    /// Environment variable: <c>MAXIO_SITE_SUBDOMAIN</c>.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle of the Maxio product family that contains the subscribable plans.
    /// Environment variable: <c>MAXIO_DEFAULT_PRODUCT_FAMILY</c>.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override for the API base address. When set, it is used verbatim
    /// instead of deriving a URL from <see cref="Subdomain"/> and <see cref="Environment"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Maxio hosting environment. The Maxio OpenAPI specification defines server URL
    /// templates per environment: "US" -> https://{site}.chargify.com and
    /// "EU" -> https://{site}.ebilling.maxio.com. Defaults to "US".
    /// Environment variable: <c>MAXIO_ENVIRONMENT</c>.
    /// </summary>
    public string Environment { get; set; } = "US";

    /// <summary>
    /// Resolves the absolute API base address for the configured site, following the
    /// server templates of the Maxio OpenAPI specification.
    /// </summary>
    /// <exception cref="MaxioNotConfiguredException">
    /// The configuration is incomplete or inconsistent (no usable base URL, bad URL,
    /// or an unsupported environment).
    /// </exception>
    public Uri ResolveBaseUri()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var overrideUri) ||
                (overrideUri.Scheme != Uri.UriSchemeHttp && overrideUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new MaxioNotConfiguredException(
                    $"Maxio:BaseUrl '{BaseUrl}' is not a valid absolute http(s) URL.");
            }

            return overrideUri;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new MaxioNotConfiguredException(
                "Maxio is not configured: set Maxio:Subdomain (env MAXIO_SITE_SUBDOMAIN) or Maxio:BaseUrl.");
        }

        var site = Subdomain.Trim();
        return Environment.Trim().ToUpperInvariant() switch
        {
            // Maxio OpenAPI spec, x-server-configuration, environment "US": https://{site}.chargify.com
            "US" => new Uri($"https://{site}.chargify.com"),
            // Maxio OpenAPI spec, x-server-configuration, environment "EU": https://{site}.ebilling.maxio.com
            "EU" => new Uri($"https://{site}.ebilling.maxio.com"),
            _ => throw new MaxioNotConfiguredException(
                $"Unsupported Maxio:Environment '{Environment}'. Supported values are 'US' and 'EU'.")
        };
    }
}