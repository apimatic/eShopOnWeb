using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the "Maxio:" configuration section. Values come from user-secrets or the
/// environment (Maxio__ApiKey, ...) - never from files in the repository.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (names the missing key, never a value) so the host refuses to start misconfigured.</summary>
    public void Validate()
    {
        Require(ApiKey, nameof(ApiKey));
        Require(Subdomain, nameof(Subdomain));
        Require(ProductFamilyHandle, nameof(ProductFamilyHandle));
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)))
        {
            throw new InvalidOperationException($"{SectionName}:{nameof(BaseUrl)} must be an absolute http(s) URL when set.");
        }
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                $"{SectionName}:{key} is not configured. Set it via user-secrets or the environment before starting the app.");
        }
    }
}
