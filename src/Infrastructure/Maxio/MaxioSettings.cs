using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing settings, bound from the <c>Maxio</c> configuration section.
/// Keep the API key in user secrets or a secret store, never in a settings file.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>Site subdomain. Not needed when <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// Optional API base address, used instead of the US address derived from the subdomain.
    /// Set it for EU-hosted sites (https://{subdomain}.ebilling.maxio.com) or a test double.
    /// </summary>
    public string? BaseUrl { get; set; }

    public IReadOnlyList<string> GetMissingKeys()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{CONFIG_NAME}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{CONFIG_NAME}:{nameof(ProductFamilyHandle)}");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain)) missing.Add($"{CONFIG_NAME}:{nameof(Subdomain)}");
        return missing;
    }

    public Uri GetBaseAddress()
    {
        var address = string.IsNullOrWhiteSpace(BaseUrl)
            ? $"https://{Subdomain!.Trim()}.chargify.com"
            : BaseUrl.Trim();

        // Without a trailing slash, relative request paths would replace the last path segment.
        return new Uri(address.EndsWith('/') ? address : address + "/", UriKind.Absolute);
    }
}
