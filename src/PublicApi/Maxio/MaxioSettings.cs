using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Strongly-typed settings for the Maxio Advanced Billing integration.
/// Bound from the "Maxio" configuration section (user-secrets / environment).
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional explicit API base address. When set it is used verbatim
    /// instead of deriving https://{Subdomain}.chargify.com.
    /// </summary>
    public string? BaseUrl { get; set; }

    public Uri GetBaseUri()
    {
        var baseUrl = !string.IsNullOrWhiteSpace(BaseUrl)
            ? BaseUrl.Trim()
            : $"https://{Subdomain.Trim()}.chargify.com";

        if (!baseUrl.EndsWith('/'))
        {
            baseUrl += "/";
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException(
                $"Maxio base address '{baseUrl}' is not a valid absolute HTTP(S) URI.");
        }

        return uri;
    }
}