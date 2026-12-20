namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Strongly typed view of the <c>Maxio</c> configuration section.
/// Values come from configuration (user-secrets in dev; the corresponding
/// environment variables / secret store in production). No defaults are
/// supplied for credentials so that a misconfigured deployment fails fast.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>API key used for Maxio authentication.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Maxio site subdomain, used to build the API base URL when <see cref="BaseUrl"/> is absent.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the product family that contains the subscribe plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional verbatim base URL override; wins over subdomain-derived URLs.</summary>
    public string? BaseUrl { get; set; }
}
