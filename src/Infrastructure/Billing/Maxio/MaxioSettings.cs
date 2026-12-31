using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. Keep the values in user-secrets or the environment,
/// never in appsettings.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. Used as the API base address in place of the one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    public IReadOnlyList<string> MissingKeys()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:{nameof(ProductFamilyHandle)}");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            missing.Add($"{SectionName}:{nameof(Subdomain)}");
        }
        return missing;
    }

    public Uri ResolveBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl)
            ? $"https://{Subdomain?.Trim()}.chargify.com"
            : BaseUrl.Trim();

        // The trailing slash keeps any path in the address when relative request paths are appended.
        if (!Uri.TryCreate(address.TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new BillingConfigurationException(
                $"{SectionName}:{nameof(BaseUrl)} or {SectionName}:{nameof(Subdomain)} does not form a valid HTTP address.");
        }
        return uri;
    }
}
