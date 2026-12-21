using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section.
/// Values are supplied via .NET user-secrets (populated from MAXIO_* environment variables)
/// so that no credentials or site-specific values live in the repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional base-address override. When present it is used verbatim instead of
    /// deriving the address from the subdomain.
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Load it from MAXIO_API_KEY into .NET user-secrets.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Load it from MAXIO_SITE_SUBDOMAIN into .NET user-secrets (or set Maxio:BaseUrl).");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured. Load it from MAXIO_DEFAULT_PRODUCT_FAMILY into .NET user-secrets.");
    }

    /// <summary>
    /// Resolves the API base address. The US Billing API host is the documented default;
    /// MAXIO_ENVIRONMENT=EU selects the documented EU host. An explicit BaseUrl always wins.
    /// </summary>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
            return BaseUrl.TrimEnd('/') + "/";

        var host = string.Equals(
            Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT"),
            "EU",
            StringComparison.OrdinalIgnoreCase)
            ? "ebilling.maxio.com"
            : "chargify.com";

        return $"https://{Subdomain}.{host}/";
    }
}
