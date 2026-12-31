using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioOptions
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The site's subdomain, i.e. the first label of https://{subdomain}.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>The API handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Replaces the address derived from <see cref="Subdomain"/>, e.g. for a site hosted in the EU.</summary>
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl.Trim();

        // Without a trailing slash, resolving a relative address would drop the last path segment.
        return new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute);
    }

    /// <summary>Describes what is wrong with the settings, without disclosing their values.</summary>
    public IReadOnlyList<string> GetErrors()
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            errors.Add($"{CONFIG_NAME}:{nameof(ApiKey)} is required.");
        }

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            errors.Add($"{CONFIG_NAME}:{nameof(ProductFamilyHandle)} is required.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                errors.Add($"{CONFIG_NAME}:{nameof(BaseUrl)} must be an absolute HTTP(S) URL.");
            }
        }
        else if (string.IsNullOrWhiteSpace(Subdomain))
        {
            errors.Add($"{CONFIG_NAME}:{nameof(Subdomain)} is required unless {CONFIG_NAME}:{nameof(BaseUrl)} is set.");
        }
        else if (Uri.CheckHostName(Subdomain) != UriHostNameType.Dns || Subdomain.Contains('.'))
        {
            errors.Add($"{CONFIG_NAME}:{nameof(Subdomain)} must be a single host name label.");
        }

        return errors;
    }
}
