using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section. No value has a default in code: the same
/// build runs against whichever site and catalog the configuration names.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional. <c>US</c> (the default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    public bool HasValidBaseUrl() =>
        string.IsNullOrWhiteSpace(BaseUrl)
        || (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp));

    public bool HasValidEnvironment() =>
        string.IsNullOrWhiteSpace(Environment)
        || Environment.Equals("US", StringComparison.OrdinalIgnoreCase)
        || Environment.Equals("EU", StringComparison.OrdinalIgnoreCase);
}
