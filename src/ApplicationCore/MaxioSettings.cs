namespace Microsoft.eShopWeb;

/// <summary>
/// Settings for the Maxio Advanced Billing integration. Values are supplied by the
/// <c>Maxio</c> configuration section (user-secrets in development). No credentials
/// or site-specific values are stored in this repository.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;

    public string Subdomain { get; set; } = string.Empty;

    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional verbatim base URL override. When set, it is used as-is instead of
    /// deriving the API address from <see cref="Subdomain"/> using the Maxio spec's server template.
    /// </summary>
    public string? BaseUrl { get; set; }
}
