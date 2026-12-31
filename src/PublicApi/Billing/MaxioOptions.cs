using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings bound from the "Maxio" configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Secret. Supply through user-secrets, environment variables or a vault.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The Maxio site. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional Maxio data centre, "US" (default) or "EU". Ignored for addressing when BaseUrl is set.</summary>
    public string? Environment { get; set; }

    internal bool UsesEuropeanEnvironment => string.Equals(Environment, "EU", StringComparison.OrdinalIgnoreCase);

    internal bool HasKnownEnvironment => string.IsNullOrWhiteSpace(Environment)
        || UsesEuropeanEnvironment
        || string.Equals(Environment, "US", StringComparison.OrdinalIgnoreCase);

    internal bool HasUsableBaseUrl => string.IsNullOrWhiteSpace(BaseUrl)
        || (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp));
}
