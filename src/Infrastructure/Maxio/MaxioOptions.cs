using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Configuration for the Maxio (Advanced Billing) integration, bound from the "Maxio"
/// configuration section:
/// <list type="bullet">
/// <item><description><c>Maxio:ApiKey</c> — Maxio API key (environment variable <c>MAXIO_API_KEY</c>).</description></item>
/// <item><description><c>Maxio:Subdomain</c> — Maxio site subdomain (environment variable <c>MAXIO_SITE_SUBDOMAIN</c>).</description></item>
/// <item><description><c>Maxio:ProductFamilyHandle</c> — handle of the product family that contains the subscribable plans (environment variable <c>MAXIO_DEFAULT_PRODUCT_FAMILY</c>).</description></item>
/// <item><description><c>Maxio:BaseUrl</c> — optional override; when set, used verbatim as the API base address instead of deriving one from the subdomain.</description></item>
/// </list>
/// No secret values are ever committed; credentials are supplied via user-secrets or
/// environment variables.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;

    public string Subdomain { get; set; } = string.Empty;

    public string ProductFamilyHandle { get; set; } = string.Empty;

    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Resolves the API base address: <c>Maxio:BaseUrl</c> when set, otherwise
    /// <c>https://{subdomain}.chargify.com</c> (the server template from the Maxio
    /// OpenAPI specification).
    /// </summary>
    public Uri ResolveBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return new Uri(EnsureTrailingSlash(BaseUrl.Trim()));
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                $"Maxio integration is not configured: set '{SectionName}:BaseUrl' or '{SectionName}:Subdomain'.");
        }

        return new Uri(EnsureTrailingSlash($"https://{Subdomain.Trim()}.chargify.com/"));
    }

    private static string EnsureTrailingSlash(string url) => url.EndsWith("/", StringComparison.Ordinal) ? url : url + "/";
}