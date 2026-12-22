using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the
/// "Maxio" configuration section. None of these values are hard-coded; they
/// come from appsettings.json, .NET user-secrets, or the MAXIO_* environment
/// variables (mapped onto these keys by PublicApi's Program.cs).
/// </summary>
public class MaxioOptions
{
    /// <summary>Name of the configuration section this options class binds to.</summary>
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (sent as the Basic-auth username; the password is "x" per the spec).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain, used to derive the API base URL when <see cref="BaseUrl"/> is not set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family that contains the subscribable plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional override: when set, used verbatim as the API base address
    /// instead of deriving one from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>True when enough configuration is present to talk to Maxio at all.</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey) &&
        (!string.IsNullOrWhiteSpace(Subdomain) || !string.IsNullOrWhiteSpace(BaseUrl));

    /// <summary>
    /// Resolves the API base address.
    /// <see cref="BaseUrl"/> wins when set; otherwise the spec's default server
    /// template <c>https://{site}.chargify.com</c> is filled in with
    /// <see cref="Subdomain"/>.
    /// </summary>
    /// <exception cref="MaxioNotConfiguredException">ApiKey, or both Subdomain and BaseUrl, are missing.</exception>
    /// <exception cref="InvalidOperationException">BaseUrl is not a valid absolute http(s) URL.</exception>
    public Uri ResolveBaseAddress()
    {
        if (!IsConfigured)
        {
            throw new MaxioNotConfiguredException();
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Maxio:BaseUrl '{BaseUrl}' is not a valid absolute http(s) URL.");
            }

            return uri;
        }

        // Maxio OpenAPI spec, servers[0].url for the default (US) environment:
        // "https://{site}.chargify.com" with {site} = the site subdomain.
        return new Uri($"https://{Subdomain}.chargify.com");
    }
}