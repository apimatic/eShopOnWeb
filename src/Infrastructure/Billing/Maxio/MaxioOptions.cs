using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio Advanced Billing API key. Keep it in user-secrets or a secret store.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain, used to derive the API address when <see cref="BaseUrl"/> is not set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>API handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address. Used as given when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// The API base address, or null when neither a usable BaseUrl nor a Subdomain is configured.
    /// </summary>
    public Uri? ResolveBaseAddress()
    {
        string address;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            address = BaseUrl;
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            // US environment. Other environments are configured through BaseUrl.
            address = $"https://{Subdomain}.chargify.com";
        }
        else
        {
            return null;
        }

        // Without the trailing slash, relative request paths would replace the last path segment.
        if (!address.EndsWith('/')) address += "/";

        return Uri.TryCreate(address, UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && ResolveBaseAddress() is not null;
}
