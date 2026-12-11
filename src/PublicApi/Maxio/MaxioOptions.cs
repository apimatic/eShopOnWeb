using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings bound from the "Maxio:" configuration section. No value is hard-coded; secrets come from
/// user-secrets / environment (MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN, MAXIO_DEFAULT_PRODUCT_FAMILY).
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MaxioOptions o) => Validate(o) is null;

    /// <summary>Returns a message naming the offending key (never a value), or null when valid.</summary>
    public static string? Validate(MaxioOptions o)
    {
        if (string.IsNullOrWhiteSpace(o.ApiKey))
            return "Maxio:ApiKey is not configured (set it via user-secrets or MAXIO_API_KEY).";
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle))
            return "Maxio:ProductFamilyHandle is not configured (set it via user-secrets or MAXIO_DEFAULT_PRODUCT_FAMILY).";
        if (!string.IsNullOrWhiteSpace(o.BaseUrl))
        {
            if (!Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                return "Maxio:BaseUrl must be an absolute http(s) URL.";
        }
        else if (string.IsNullOrWhiteSpace(o.Subdomain))
        {
            return "Maxio:Subdomain is not configured (set it via user-secrets or MAXIO_SITE_SUBDOMAIN) and Maxio:BaseUrl is not set.";
        }
        return null;
    }
}
