using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings of the "Maxio" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>API key. A secret: supply it through user-secrets, environment or a secret store.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Site subdomain. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional API base address, used as given instead of the one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);

    public bool HasValidBaseUrl =>
        !HasBaseUrl
        || (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp));
}
