using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioConfigurationExtensions
{
    public static void AddMaxioEnvironmentOverrides(this ConfigurationManager configuration)
    {
        var overrides = new Dictionary<string, string?>();
        AddIfMissing(configuration, overrides, "Maxio:ApiKey", Environment.GetEnvironmentVariable("MAXIO_API_KEY"));
        AddIfMissing(configuration, overrides, "Maxio:Subdomain", Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));
        AddIfMissing(configuration, overrides, "Maxio:ProductFamilyHandle", Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY"));

        if (overrides.Count > 0)
        {
            configuration.AddInMemoryCollection(overrides);
        }
    }

    private static void AddIfMissing(IConfiguration configuration, IDictionary<string, string?> overrides, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(configuration[key]))
        {
            overrides[key] = value;
        }
    }
}
