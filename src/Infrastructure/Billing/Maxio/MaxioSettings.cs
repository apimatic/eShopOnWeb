using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. Supply values through user-secrets or
/// environment variables (e.g. Maxio__ApiKey); never commit them.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The site's subdomain on the US environment. Ignored when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address, used as is. Needed for sites hosted in Maxio's EU environment.</summary>
    public string? BaseUrl { get; set; }

    public IReadOnlyList<string> GetValidationErrors()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            errors.Add($"{CONFIG_NAME}:{nameof(ApiKey)} is required.");
        }
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            errors.Add($"{CONFIG_NAME}:{nameof(ProductFamilyHandle)} is required.");
        }
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
            {
                errors.Add($"{CONFIG_NAME}:{nameof(Subdomain)} (or {CONFIG_NAME}:{nameof(BaseUrl)}) is required.");
            }
            else if (Uri.CheckHostName(Subdomain) != UriHostNameType.Dns)
            {
                errors.Add($"{CONFIG_NAME}:{nameof(Subdomain)} is not a valid subdomain.");
            }
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            errors.Add($"{CONFIG_NAME}:{nameof(BaseUrl)} must be an absolute http(s) URL.");
        }
        return errors;
    }

    /// <summary>
    /// The API base address. Always ends with a slash so relative request paths append to any path in <see cref="BaseUrl"/>.
    /// </summary>
    public Uri GetBaseAddress()
    {
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;
        return new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
    }
}
