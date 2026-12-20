namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Configuration;

/// <summary>
/// Strongly typed settings for the Maxio Advanced Billing integration.
/// Values are supplied by the <c>Maxio</c> configuration section
/// (user secrets in development, environment variables in deployed environments).
/// No credential or catalog value is hard-coded here.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key, sent as the username of HTTP Basic auth.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Advanced Billing site subdomain used by the spec's server URL template.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Stable API handle of the product family that contains the subscription plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional verbatim API base address override. When set, it is used instead of
    /// the subdomain-derived URL from the Maxio OpenAPI server configuration.
    /// </summary>
    public string? BaseUrl { get; set; }
}
