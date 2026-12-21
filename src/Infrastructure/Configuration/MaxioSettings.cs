using System;

namespace Microsoft.eShopWeb.Infrastructure.Configuration;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section. Values are supplied
/// by environment variables or .NET user-secrets, never by source-controlled files.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional API base address override. When set it is used instead of deriving
    /// an address from the subdomain (useful for proxies and regional endpoints).
    /// </summary>
    public string? BaseUrl { get; set; }

    public string GetBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl.EndsWith('/') ? BaseUrl : BaseUrl + "/";
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain must be configured when Maxio:BaseUrl is not set.");
        }

        return $"https://{Subdomain}.chargify.com/";
    }
}
