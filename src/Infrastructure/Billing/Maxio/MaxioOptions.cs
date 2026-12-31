using System;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. Supply the API key through user-secrets or a secret store.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used as the API base address instead of one derived from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    public Uri ResolveBaseAddress()
    {
        string address;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            address = BaseUrl;
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            // Restrict to a host label so a bad value cannot send the API key to another host.
            if (!Regex.IsMatch(Subdomain, "^[A-Za-z0-9-]+$"))
            {
                throw new BillingConfigurationException($"{SectionName}:{nameof(Subdomain)} is not a valid site subdomain.");
            }

            // Server template from the Maxio OpenAPI specification (US environment).
            address = $"https://{Subdomain}.chargify.com";
        }
        else
        {
            throw new BillingConfigurationException($"Billing is not configured: set {SectionName}:{nameof(Subdomain)} or {SectionName}:{nameof(BaseUrl)}.");
        }

        // A trailing slash keeps any path in the base address when relative paths are appended.
        if (!Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new BillingConfigurationException($"{SectionName}:{nameof(BaseUrl)} is not an absolute http(s) URL.");
        }

        return uri;
    }
}
