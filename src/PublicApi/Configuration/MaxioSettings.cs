using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Configuration;

/// <summary>
/// The four Maxio settings bound from the <c>Maxio:</c> configuration section.
/// Values are supplied by user-secrets or environment mapping, never by repository files.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required]
    public string ApiKey { get; set; } = string.Empty;

    [Required]
    public string Subdomain { get; set; } = string.Empty;

    [Required]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    public string? BaseUrl { get; set; }
}

/// <summary>
/// Maps the deployment's Maxio environment variables onto the four <c>Maxio:</c>
/// configuration keys. Only values that are actually present are added, so
/// user-secrets and other configuration sources remain valid fallbacks.
/// </summary>
public static class MaxioConfigurationMapping
{
    public static void AddEnvironmentValues(IConfigurationBuilder configuration)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        Add(values, "Maxio:ApiKey", "MAXIO_API_KEY");
        Add(values, "Maxio:Subdomain", "MAXIO_SITE_SUBDOMAIN");
        Add(values, "Maxio:ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY");
        Add(values, "Maxio:BaseUrl", "MAXIO_BASE_URL");

        if (values.Count > 0)
        {
            configuration.AddInMemoryCollection(values);
        }
    }

    private static void Add(Dictionary<string, string?> values, string configurationKey, string environmentVariable)
    {
        var value = Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            values[configurationKey] = value;
        }
    }
}
