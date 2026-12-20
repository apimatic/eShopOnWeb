namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing client. Values are supplied through the
/// <c>Maxio</c> configuration section (environment variables / .NET user-secrets), never
/// from source control.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (used as the HTTP Basic user name).</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Site subdomain, used to derive the API base URL when <see cref="BaseUrl"/> is empty.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the product family that holds the subscription plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional verbatim base URL override; wins over subdomain-based derivation.</summary>
    public string? BaseUrl { get; set; }
}
