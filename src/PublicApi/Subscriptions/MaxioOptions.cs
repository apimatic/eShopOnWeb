using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Bound from the "Maxio:" configuration section. No values are hard-coded.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MaxioOptions o) =>
        !string.IsNullOrWhiteSpace(o.ApiKey)
        && !string.IsNullOrWhiteSpace(o.ProductFamilyHandle)
        && (!string.IsNullOrWhiteSpace(o.BaseUrl)
            ? Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _) && !o.BaseUrl.Contains("{site}", StringComparison.OrdinalIgnoreCase)
            : !string.IsNullOrWhiteSpace(o.Subdomain));
}
