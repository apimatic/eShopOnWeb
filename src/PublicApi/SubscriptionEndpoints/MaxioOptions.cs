namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Settings for the Maxio Advanced Billing integration.
/// Values are bound from configuration keys Maxio:ApiKey, Maxio:Subdomain,
/// Maxio:ProductFamilyHandle and Maxio:BaseUrl. The values themselves are never
/// stored in source control; they come from user-secrets or environment variables.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional absolute base URL. When set it is used verbatim instead of the
    /// server templating described by the Maxio OpenAPI specification.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Maxio hosting environment (US or EU), used only when deriving a base URL
    /// from the subdomain. Populated from MAXIO_ENVIRONMENT, not from a secret.
    /// </summary>
    public string Environment { get; set; } = "US";
}
