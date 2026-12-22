using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Bound from the "Maxio" configuration section. Values are supplied out-of-band
/// (e.g. .NET user-secrets or environment-specific configuration) and are never
/// stored in the repository.
/// </summary>
public class MaxioOptions
{
    /// <summary>Name of the configuration section this options class binds to.</summary>
    public const string SectionName = "Maxio";

    /// <summary>
    /// Maxio Billing API key. Used as the username for HTTP Basic authentication
    /// (the password is the literal "X", per the Maxio Billing API authentication docs).
    /// Config key: <c>Maxio:ApiKey</c>.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// The Maxio site subdomain (e.g. the part before ".chargify.com" in the site URL).
    /// Used to derive the API base URL when <see cref="BaseUrl"/> is not set.
    /// Config key: <c>Maxio:Subdomain</c>.
    /// </summary>
    public string? Subdomain { get; set; }

    /// <summary>
    /// Handle (or numeric id) of the Maxio product family that contains the
    /// subscription plans offered by eShopOnWeb. Config key: <c>Maxio:ProductFamilyHandle</c>.
    /// </summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override for the Billing API base address. When set, it is used
    /// verbatim; otherwise the base URL is derived from <see cref="Subdomain"/> as
    /// https://{subdomain}.chargify.com. Config key: <c>Maxio:BaseUrl</c>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the Billing API base address, preferring the explicit
    /// <see cref="BaseUrl"/> override over the subdomain-derived URL.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when neither <see cref="BaseUrl"/> nor <see cref="Subdomain"/> is configured.
    /// </exception>
    public Uri ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return new Uri(BaseUrl!);
        }

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            return new Uri($"https://{Subdomain!.Trim()}.chargify.com");
        }

        throw new InvalidOperationException(
            $"Maxio is not configured. Set '{SectionName}:BaseUrl' or '{SectionName}:Subdomain' " +
            "(for example via .NET user-secrets, sourced from the MAXIO_SITE_SUBDOMAIN environment variable).");
    }
}