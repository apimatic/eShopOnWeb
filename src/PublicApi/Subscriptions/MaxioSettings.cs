namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Bound from the Maxio configuration section. Values come from user-secrets in
/// development (loaded from MAXIO_* environment variables) or from Maxio__* environment
/// variables in deployment; none are stored in this repository.
/// </summary>
public sealed class MaxioSettings
{
    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional verbatim API base-URL override. When blank, the SDK derives the URL
    /// from <see cref="Subdomain"/> and the selected server environment.
    /// </summary>
    public string? BaseUrl { get; set; }
}
