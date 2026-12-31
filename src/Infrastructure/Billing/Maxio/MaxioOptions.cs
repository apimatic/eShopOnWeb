using System;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings of the Maxio Advanced Billing site. The API key belongs in user secrets or a vault, never in appsettings.
/// </summary>
public class MaxioOptions
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    /// <summary>API handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address, used verbatim instead of the one derived from <see cref="Subdomain"/>
    /// (for example for a site hosted in the EU).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>The API base address without trailing slash.</summary>
    public string GetApiBaseAddress()
    {
        return string.IsNullOrWhiteSpace(BaseUrl)
            ? $"https://{Subdomain}.chargify.com"
            : BaseUrl.TrimEnd('/');
    }

    /// <summary>Describes what is wrong with the settings, or returns null when they are usable.</summary>
    public string? GetConfigurationError()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            return $"{CONFIG_NAME}:{nameof(ApiKey)} is not set";
        }
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            return $"{CONFIG_NAME}:{nameof(ProductFamilyHandle)} is not set";
        }
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var isHttpAddress = Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
            return isHttpAddress ? null : $"{CONFIG_NAME}:{nameof(BaseUrl)} is not an absolute http(s) address";
        }
        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            return $"{CONFIG_NAME}:{nameof(Subdomain)} is not set";
        }
        // The API key is sent to this host, so do not let a malformed value point somewhere else.
        return Regex.IsMatch(Subdomain, @"\A[A-Za-z0-9-]+\z")
            ? null
            : $"{CONFIG_NAME}:{nameof(Subdomain)} is not a valid subdomain";
    }
}
