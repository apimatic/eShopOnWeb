using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section.
/// Values come from user secrets / environment (MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN,
/// MAXIO_DEFAULT_PRODUCT_FAMILY); no values are stored in this repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;

    public string Subdomain { get; set; } = string.Empty;

    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional full API base URL override; used verbatim when supplied.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Resolves the API base address. An explicit override always wins; otherwise the
    /// site subdomain is combined with the documented Maxio base URI for the environment.
    /// </summary>
    public static string ResolveBaseUrl(string? baseUrl, string? subdomain, string? environment)
    {
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            return baseUrl;
        }

        if (string.IsNullOrWhiteSpace(subdomain))
        {
            throw new InvalidOperationException(
                "Maxio is not configured: set Maxio:BaseUrl or Maxio:Subdomain.");
        }

        var site = subdomain.Trim();
        var isEu = string.Equals(environment, "EU", StringComparison.OrdinalIgnoreCase);

        // Documented Maxio base URIs: https://{site}.chargify.com (US) and
        // https://{site}.ebilling.maxio.com (EU).
        return isEu
            ? $"https://{site}.ebilling.maxio.com"
            : $"https://{site}.chargify.com";
    }
}
