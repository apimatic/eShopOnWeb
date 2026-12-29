using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Bound from the "Maxio" configuration section. No value is ever defaulted or committed:
/// Maxio:ApiKey comes from user-secrets / environment, the rest from configuration.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (naming the missing key, never a value) when the configuration is unusable.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (BaseUrl is not null)
        {
            if (string.IsNullOrWhiteSpace(BaseUrl) ||
                !Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException("Maxio:BaseUrl, when set, must be an absolute http(s) URL.");
        }
    }
}
