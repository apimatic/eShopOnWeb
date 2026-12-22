namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

/// <summary>
/// Connection settings for the Maxio (Chargify Advanced Billing) API.
/// Bound from the "Maxio" configuration section.
///
/// Values must be supplied out-of-band (never committed):
///   - <c>Maxio:ApiKey</c>              (environment variable MAXIO_API_KEY)
///   - <c>Maxio:Subdomain</c>           (environment variable MAXIO_SITE_SUBDOMAIN)
///   - <c>Maxio:ProductFamilyHandle</c> (environment variable MAXIO_DEFAULT_PRODUCT_FAMILY)
///   - <c>Maxio:BaseUrl</c>             (optional override)
///
/// In the Development environment these can be stored with the .NET user-secrets
/// tool, e.g.: dotnet user-secrets set --project src/PublicApi "Maxio:ApiKey" "..."
/// </summary>
public class MaxioOptions
{
    public const string ConfigurationSectionName = "Maxio";

    /// <summary>
    /// Maxio site API key. Used as the username of HTTP Basic authentication
    /// (the password is the literal "X", per the Maxio Billing API authentication scheme).
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Maxio site subdomain. The API base address defaults to
    /// <c>https://{Subdomain}.chargify.com</c> unless <see cref="BaseUrl"/> is set.
    /// </summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>
    /// Handle of the Maxio product family that contains the subscription plans
    /// offered by this application.
    /// </summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional API base address override. When set, it is used verbatim instead of
    /// deriving the address from <see cref="Subdomain"/> (e.g. for an API gateway).
    /// </summary>
    public string? BaseUrl { get; set; }
}