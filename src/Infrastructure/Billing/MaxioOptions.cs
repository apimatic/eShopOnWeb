using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws with the missing configuration KEY name (never a value).</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException($"{SectionName}:{nameof(ApiKey)} is not configured (user-secrets or environment).");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException($"{SectionName}:{nameof(ProductFamilyHandle)} is not configured.");
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
                throw new InvalidOperationException($"{SectionName}:{nameof(Subdomain)} is not configured (required unless {SectionName}:{nameof(BaseUrl)} is set).");
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException($"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL.");
        }
    }
}
