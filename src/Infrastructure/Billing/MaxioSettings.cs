using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Bound from the "Maxio" configuration section. Supply the API key through user-secrets
/// or the environment, never through a settings file.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The site subdomain. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address. Overrides the US address derived from the subdomain
    /// (EU-hosted sites set this to https://{site}.ebilling.maxio.com).
    /// </summary>
    public string? BaseUrl { get; set; }

    public string ResolveBaseUrl() =>
        string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.TrimEnd('/');

    /// <summary>Describes what is wrong with the settings, or returns null when they are usable.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return "Maxio:ApiKey is not set.";
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) return "Maxio:ProductFamilyHandle is not set.";

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
                   (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? null
                : "Maxio:BaseUrl is not an absolute http(s) address.";
        }

        // The subdomain becomes part of a host name, so it must not be able to change the host.
        return Subdomain is not null && Regex.IsMatch(Subdomain, @"\A[A-Za-z0-9-]+\z")
            ? null
            : "Maxio:Subdomain is not set or is not a valid subdomain.";
    }
}
