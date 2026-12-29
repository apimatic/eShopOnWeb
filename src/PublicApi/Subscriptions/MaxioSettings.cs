using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settings bound from the "Maxio:" configuration section. Nothing here has a default value:
/// credentials come from user-secrets / environment (Maxio__ApiKey, ...) and the catalog from configuration.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional. When set it is used verbatim as the API base address instead of deriving one from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// Binds and validates the section. Throws at startup (the host refuses to boot) naming the missing key,
    /// never echoing a value.
    /// </summary>
    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = new MaxioSettings();
        configuration.GetSection(SectionName).Bind(settings);

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.Subdomain) && string.IsNullOrWhiteSpace(settings.BaseUrl)) missing.Add($"{SectionName}:Subdomain");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle)) missing.Add($"{SectionName}:ProductFamilyHandle");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Maxio configuration is incomplete. Set via user-secrets or environment: {string.Join(", ", missing)}.");
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl)
            && !(Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
        {
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute http(s) URL when set.");
        }

        settings.BaseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
        return settings;
    }
}
