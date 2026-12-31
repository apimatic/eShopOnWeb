using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Bound from the <c>Maxio</c> configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>API key of the Maxio site. A secret: user-secrets or the host's secret store only.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain; not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address, used as given instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    internal bool HasValidBaseUrl =>
        string.IsNullOrWhiteSpace(BaseUrl)
        || (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp));
}
