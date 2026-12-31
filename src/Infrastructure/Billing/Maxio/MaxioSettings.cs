using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// The <c>Maxio:</c> configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used as-is in place of the address derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional hosting region, "US" (default) or "EU". Ignored when <see cref="BaseUrl"/> is set.</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Builds the API base address following the server templates in the Maxio OpenAPI specification.
    /// </summary>
    public Uri GetBaseAddress()
    {
        string url;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            url = BaseUrl.Trim();
        }
        else
        {
            var site = Require(Subdomain, nameof(Subdomain)).Trim();
            if (Uri.CheckHostName(site) != UriHostNameType.Dns)
            {
                throw new BillingConfigurationException($"{SectionName}:{nameof(Subdomain)} is not a valid subdomain.");
            }

            var region = string.IsNullOrWhiteSpace(Environment) ? "US" : Environment.Trim().ToUpperInvariant();
            url = region switch
            {
                "US" => $"https://{site}.chargify.com",
                "EU" => $"https://{site}.ebilling.maxio.com",
                _ => throw new BillingConfigurationException($"{SectionName}:{nameof(Environment)} must be US or EU.")
            };
        }

        // Without a trailing slash, relative request paths would replace the last path segment.
        if (!url.EndsWith('/'))
        {
            url += "/";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps))
        {
            throw new BillingConfigurationException($"{SectionName}:{nameof(BaseUrl)} must be an absolute http(s) URL.");
        }

        return address;
    }

    public string GetApiKey() => Require(ApiKey, nameof(ApiKey));

    public string GetProductFamilyHandle() => Require(ProductFamilyHandle, nameof(ProductFamilyHandle));

    private static string Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new BillingConfigurationException($"{SectionName}:{key} is not configured.");
        }

        return value;
    }
}
