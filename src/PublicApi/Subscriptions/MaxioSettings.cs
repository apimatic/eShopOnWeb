using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the <c>Maxio:</c> configuration section. No values live in the repository.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (Maxio:ApiKey). Supply via user-secrets or the host's config/env.</summary>
    public string? ApiKey { get; set; }
    /// <summary>Maxio site subdomain (Maxio:Subdomain).</summary>
    public string? Subdomain { get; set; }
    /// <summary>Handle of the product family that holds the plans (Maxio:ProductFamilyHandle).</summary>
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional API base address override (Maxio:BaseUrl). Used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MaxioSettings s) =>
        !string.IsNullOrWhiteSpace(s.ApiKey)
        && !string.IsNullOrWhiteSpace(s.Subdomain)
        && !string.IsNullOrWhiteSpace(s.ProductFamilyHandle)
        && (string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _));
}
