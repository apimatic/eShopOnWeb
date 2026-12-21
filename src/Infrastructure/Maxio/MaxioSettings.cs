namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Strongly typed representation of the <c>Maxio</c> configuration section.
/// All values come from configuration/environment (user-secrets in development);
/// none are hard-coded in source or repository settings files.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;

    public string Subdomain { get; set; } = string.Empty;

    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional verbatim override of the API base address. When absent the
    /// Advanced Billing server URL template (https://{site}.chargify.com) is used.
    /// </summary>
    public string? BaseUrl { get; set; }

    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            // Used exactly as configured; request paths are absolute so any
            // path component or trailing slash in the override is preserved.
            return BaseUrl!;
        }

        return $"https://{Subdomain}.chargify.com";
    }
}
