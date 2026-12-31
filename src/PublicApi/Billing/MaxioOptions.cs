using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing settings, bound from the "Maxio" configuration section.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Secret. Supply through user-secrets or the environment, never a settings file.</summary>
    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public bool HasBaseUrl => !string.IsNullOrWhiteSpace(BaseUrl);

    public bool HasValidBaseUrl =>
        !HasBaseUrl ||
        (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
         (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp));
}
