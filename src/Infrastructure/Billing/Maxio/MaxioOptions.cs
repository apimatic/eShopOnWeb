using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section. Secrets belong in user-secrets
/// or environment variables, never in files under source control.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>The site subdomain, used to build the base address when <see cref="BaseUrl"/> is not set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used as the API base address as given.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// The API base address, or null when neither setting yields a usable one. The template is
    /// the specification's US production server; other environments set <see cref="BaseUrl"/>.
    /// </summary>
    public Uri? ResolveBaseAddress()
    {
        string address;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            address = BaseUrl.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            address = $"https://{Subdomain.Trim()}.chargify.com";
        }
        else
        {
            return null;
        }

        // Without the trailing slash, relative paths would replace the last segment of BaseUrl.
        if (!address.EndsWith('/')) address += "/";

        return Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? uri
                : null;
    }

    /// <summary>Names of the settings that still need a value.</summary>
    public string[] MissingSettings()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        if (ResolveBaseAddress() is null) missing.Add($"{SectionName}:{nameof(Subdomain)} or {SectionName}:{nameof(BaseUrl)}");
        return missing.ToArray();
    }
}
