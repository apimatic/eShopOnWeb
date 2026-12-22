using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration, bound from the "Maxio"
/// configuration section. Values are never hard-coded; when a configured value is
/// missing, the corresponding environment variable is used as a fallback so the same
/// build can run against any Maxio site and catalog.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (HTTP Basic username; the password is always "x" per the Maxio spec).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain, used to derive the API base URL when <see cref="BaseUrl"/> is not set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Maxio hosting environment ("US" or "EU"), used together with <see cref="Subdomain"/> to derive the base URL.</summary>
    public string? Environment { get; set; }

    /// <summary>Optional override: when set, used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Handle of the product family that contains the subscribable plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    public string ResolveApiKey() =>
        FirstNonEmpty(ApiKey, ReadEnvironmentVariable("MAXIO_API_KEY"))
            ?? throw new InvalidOperationException(
                "Maxio is not configured: set Maxio:ApiKey (or the MAXIO_API_KEY environment variable).");

    public string ResolveProductFamilyHandle() =>
        FirstNonEmpty(ProductFamilyHandle, ReadEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY"))
            ?? throw new InvalidOperationException(
                "Maxio is not configured: set Maxio:ProductFamilyHandle (or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable).");

    /// <summary>
    /// Resolves the API base address: <see cref="BaseUrl"/> verbatim when set, otherwise
    /// derived from the subdomain per the Maxio OpenAPI server templates
    /// (US: https://{site}.chargify.com, EU: https://{site}.ebilling.maxio.com).
    /// </summary>
    public string ResolveBaseUrl()
    {
        var baseUrl = FirstNonEmpty(BaseUrl);
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            return baseUrl.TrimEnd('/');
        }

        var subdomain = FirstNonEmpty(Subdomain, ReadEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));
        if (string.IsNullOrWhiteSpace(subdomain))
        {
            throw new InvalidOperationException(
                "Maxio is not configured: set Maxio:BaseUrl, or Maxio:Subdomain (or the MAXIO_SITE_SUBDOMAIN environment variable).");
        }

        var environment = FirstNonEmpty(Environment, ReadEnvironmentVariable("MAXIO_ENVIRONMENT")) ?? "US";
        var host = string.Equals(environment, "EU", StringComparison.OrdinalIgnoreCase)
            ? $"{subdomain}.ebilling.maxio.com"
            : $"{subdomain}.chargify.com";

        return $"https://{host}".TrimEnd('/');
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static string? ReadEnvironmentVariable(string name) => System.Environment.GetEnvironmentVariable(name);
}