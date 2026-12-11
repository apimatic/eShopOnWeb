using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio:" configuration section. No value is hard-coded; secrets come from user-secrets / environment.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (Maxio:ApiKey).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain (Maxio:Subdomain).</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family offering the plans (Maxio:ProductFamilyHandle).</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address override, used verbatim when set (Maxio:BaseUrl).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws at startup, naming the missing key (never its value).</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException($"{SectionName}:ApiKey is not configured. Set it via user-secrets or environment ({SectionName}__ApiKey).");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException($"{SectionName}:Subdomain is not configured. Set it via user-secrets or environment ({SectionName}__Subdomain).");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException($"{SectionName}:ProductFamilyHandle is not configured. Set it via user-secrets or environment ({SectionName}__ProductFamilyHandle).");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute http(s) URL when set.");
    }
}
