using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio:" configuration section. No values live in the repo.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (naming keys, never values) when required settings are missing or blank.</summary>
    public void EnsureValid()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(Subdomain)) missing.Add($"{SectionName}:{nameof(Subdomain)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Maxio configuration is incomplete. Set: " + string.Join(", ", missing) +
                " (user-secrets, environment variables or another configuration source).");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
        {
            throw new InvalidOperationException($"{SectionName}:{nameof(BaseUrl)} must be an absolute http(s) URL when set.");
        }
    }
}
