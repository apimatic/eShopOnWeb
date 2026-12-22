using System;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Bound from the "Maxio" configuration section. No values are hard-coded: the same
/// build can run against any Maxio site and any product family.
/// </summary>
public class MaxioOptions
{
    /// <summary>Name of the configuration section this options class binds from.</summary>
    public const string SectionName = "Maxio";

    /// <summary>
    /// Maxio API key (bound from the <c>Maxio:ApiKey</c> configuration key).
    /// Used as the username of the HTTP Basic credential defined by the Maxio OpenAPI
    /// specification (password is always the literal "x").
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Maxio site subdomain (bound from the <c>Maxio:Subdomain</c> configuration key).
    /// Used to derive the API base address (<c>https://{subdomain}.chargify.com</c>, the
    /// default production server from the Maxio OpenAPI specification) when
    /// <see cref="BaseUrl"/> is not set.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// API handle of the product family that contains the subscribable plans
    /// (bound from the <c>Maxio:ProductFamilyHandle</c> configuration key).
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override (bound from the <c>Maxio:BaseUrl</c> configuration key). When set,
    /// it is used verbatim as the API base address instead of deriving one from
    /// <see cref="Subdomain"/>. Useful for sites hosted outside the default US environment
    /// (e.g. <c>https://{subdomain}.ebilling.maxio.com</c>) or for pointing at a proxy.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the absolute API base address: <see cref="BaseUrl"/> when set (validated as an
    /// absolute URI), otherwise <c>https://{Subdomain}.chargify.com</c>. Returns null when
    /// neither can produce an address; callers surface a configuration error in that case.
    /// </summary>
    public Uri? BaseUri
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(BaseUrl))
            {
                if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var configured) &&
                    (configured.Scheme == Uri.UriSchemeHttp || configured.Scheme == Uri.UriSchemeHttps))
                {
                    return configured;
                }

                throw new MaxioConfigurationException(
                    $"Maxio:{nameof(BaseUrl)} is not a valid absolute http(s) URI.");
            }

            if (!string.IsNullOrWhiteSpace(Subdomain))
            {
                // Default production server from the Maxio OpenAPI specification:
                // https://{site}.chargify.com
                return new Uri($"https://{Subdomain}.chargify.com");
            }

            return null;
        }
    }
}