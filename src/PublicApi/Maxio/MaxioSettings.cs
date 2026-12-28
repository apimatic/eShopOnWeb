using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (secret - user-secrets / environment only).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans are offered.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional: used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (naming the config key, never a value) when a required key is missing/blank.</summary>
    public void EnsureValid()
    {
        Require(ApiKey, $"{SectionName}:ApiKey");
        Require(Subdomain, $"{SectionName}:Subdomain");
        Require(ProductFamilyHandle, $"{SectionName}:ProductFamilyHandle");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
        {
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute http(s) URL when set.");
        }
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{key} is not configured. Set it via user-secrets or environment variable before starting the app.");
    }
}
