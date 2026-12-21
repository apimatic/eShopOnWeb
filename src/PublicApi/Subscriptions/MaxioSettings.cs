namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settings for the Maxio Advanced Billing integration.
///
/// Values are bound from the "Maxio" configuration section (user-secrets in development).
/// No credentials or catalog handles are hard-coded in this project.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Billing API key (sent as the HTTP Basic username, with "X" as password).</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Site subdomain, used to derive https://{subdomain}.chargify.com when BaseUrl is not set.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the product family that contains the subscribe plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional absolute API base URL override. Used verbatim when supplied.</summary>
    public string? BaseUrl { get; set; }
}
