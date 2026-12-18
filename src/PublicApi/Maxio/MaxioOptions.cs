namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Bound from the <c>Maxio</c> configuration section.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;

    public string Subdomain { get; set; } = string.Empty;

    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional API base address override. When set it is used verbatim instead of
    /// deriving the URL from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }
}
