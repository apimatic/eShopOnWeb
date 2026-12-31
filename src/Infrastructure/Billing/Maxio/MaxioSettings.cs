using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used as the API base address instead of the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public IReadOnlyList<string> GetConfigurationErrors()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            errors.Add("Maxio:ApiKey is not set.");
        }
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            errors.Add("Maxio:ProductFamilyHandle is not set.");
        }
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            errors.Add("Set Maxio:Subdomain or Maxio:BaseUrl.");
        }
        else if (GetBaseAddress() == null)
        {
            errors.Add("Maxio:BaseUrl or Maxio:Subdomain does not form a valid http(s) address.");
        }
        return errors;
    }

    /// <summary>
    /// The API base address, always ending in "/" so that relative paths keep any path prefix.
    /// The default is the specification's US production server, https://{site}.chargify.com.
    /// Sites hosted elsewhere (for example EU) set <see cref="BaseUrl"/>.
    /// </summary>
    public Uri? GetBaseAddress()
    {
        string url;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            url = BaseUrl.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain) && Uri.CheckHostName(Subdomain.Trim()) == UriHostNameType.Dns)
        {
            url = $"https://{Subdomain.Trim()}.chargify.com";
        }
        else
        {
            return null;
        }

        return Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri
            : null;
    }
}
