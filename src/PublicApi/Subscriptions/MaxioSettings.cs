using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section. Values are supplied by
/// user-secrets or environment variables; none of them live in the repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            return BaseUrl;
        }

        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio is not configured. Set Maxio:Subdomain (MAXIO_SITE_SUBDOMAIN) or Maxio:BaseUrl.");
        }

        return $"https://{Subdomain}.chargify.com";
    }
}

/// <summary>
/// Maps the sandbox's documented MAXIO_* environment variables onto the exact
/// <c>Maxio:</c> configuration keys. Added last so an environment-specific site or
/// catalog can override user-secrets without rebuilding.
/// </summary>
public static class MaxioEnvironmentConfiguration
{
    public static void AddTo(IConfigurationBuilder configuration)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        Add(values, "ApiKey", "MAXIO_API_KEY");
        Add(values, "Subdomain", "MAXIO_SITE_SUBDOMAIN");
        Add(values, "ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY");
        Add(values, "BaseUrl", "MAXIO_BASE_URL");

        if (values.Count > 0)
        {
            configuration.AddInMemoryCollection(values);
        }
    }

    private static void Add(IDictionary<string, string?> values, string key, string environmentVariable)
    {
        var value = Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            values[$"{MaxioSettings.SectionName}:{key}"] = value;
        }
    }
}
