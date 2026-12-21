namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section.
/// Every value comes from configuration (user-secrets in local development); nothing is hard-coded.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Advanced Billing API key. Sent as the Basic auth username; the password is always "x" per the spec.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Site subdomain used to build the default server URL from the OpenAPI server template.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the product family that contains the plans offered by this app.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional verbatim base URL override. When set, no URL is derived from the subdomain.</summary>
    public string BaseUrl { get; set; } = string.Empty;
}
