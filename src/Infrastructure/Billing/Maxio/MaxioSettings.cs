namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. ApiKey is a secret: supply it through user-secrets,
/// environment variables or a vault, never through a file in the repository.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional. Used verbatim as the API base address instead of the one derived from
    /// <see cref="Subdomain"/>, e.g. for EU sites (https://{subdomain}.ebilling.maxio.com).
    /// </summary>
    public string? BaseUrl { get; set; }

    public string GetBaseAddress() =>
        string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;
}
