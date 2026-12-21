namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings for the Maxio Advanced Billing integration.
/// Every value is supplied through the "Maxio" configuration section; nothing is hard-coded.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Advanced Billing API key, used as the HTTP Basic user name.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Site subdomain; the API host is derived from it unless BaseUrl is supplied.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the product family that owns the subscribable plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional verbatim API base address override.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API root. A configured BaseUrl always wins and is used verbatim.
    /// Otherwise Maxio's documented https://{subdomain}.chargify.com host pattern is used.
    /// </summary>
    public string GetApiBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl!;
        }

        return $"https://{Subdomain}.chargify.com";
    }
}
