namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Settings bound from the "Maxio" configuration section. Values come from
/// environment variables loaded into .NET user-secrets; none are embedded here.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional absolute API base URL. When supplied it is used verbatim
    /// instead of deriving https://{subdomain}.chargify.com.
    /// </summary>
    public string? BaseUrl { get; set; }
}
