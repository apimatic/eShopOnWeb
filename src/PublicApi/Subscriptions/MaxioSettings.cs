using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settings bound from the "Maxio:" configuration section. Nothing here has a default value:
/// the same build runs against any Maxio site and catalog.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional. When set, used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Binds and validates; throws at startup naming each missing key (never a value).</summary>
    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.Subdomain) && string.IsNullOrWhiteSpace(settings.BaseUrl)) missing.Add($"{SectionName}:Subdomain");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle)) missing.Add($"{SectionName}:ProductFamilyHandle");
        if (missing.Count > 0)
            throw new InvalidOperationException(
                "Maxio is not configured. Set " + string.Join(", ", missing) + " (user-secrets or environment) before starting the host.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute URL.");
        return settings;
    }
}
