using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section.
/// The values are supplied by .NET user-secrets, populated from the MAXIO_* environment variables;
/// no credential or catalog value is stored in this repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional verbatim base URL override. When empty, the URL is derived from the subdomain.</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Resolves the Billing API base address. Direct API environments are documented as
    /// https://{site}.chargify.com (US) and https://{site}.ebilling.maxio.com (EU).
    /// </summary>
    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            var overrideUrl = BaseUrl.Trim();
            return overrideUrl.EndsWith('/') ? overrideUrl : overrideUrl + "/";
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new BillingValidationException("Maxio:Subdomain is required when Maxio:BaseUrl is not set.");
        }

        var environment = (Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT") ?? "US").Trim();
        var host = environment.Equals("EU", StringComparison.OrdinalIgnoreCase)
            ? $"{Subdomain}.ebilling.maxio.com"
            : $"{Subdomain}.chargify.com";

        return $"https://{host}/";
    }
}
