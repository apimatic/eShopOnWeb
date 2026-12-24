namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration. Bound from the
/// <c>Maxio</c> configuration section (user-secrets, environment, etc.).
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional absolute base address. When set it is used verbatim instead of
    /// deriving https://{Subdomain}.chargify.com from the subdomain.
    /// </summary>
    public string? BaseUrl { get; set; }
}
