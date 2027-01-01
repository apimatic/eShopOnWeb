using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Bound from the "Maxio:" configuration section. Secrets come from user-secrets / host configuration only.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional plan handle used when a subscribe request names none.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>Throws naming the offending keys (never their values).</summary>
    public void EnsureValid()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException($"{SectionName}:ApiKey is not configured. Set it via user-secrets or host configuration before starting the app.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException($"{SectionName}:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException($"{SectionName}:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute http(s) URL when set.");
    }
}
