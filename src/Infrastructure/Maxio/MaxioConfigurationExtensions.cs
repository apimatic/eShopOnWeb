using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioConfigurationExtensions
{
    /// <summary>
    /// Maps the deployment environment variables onto the <c>Maxio:</c>
    /// configuration keys. Values are read at runtime and are never stored in
    /// the repository. User-secrets remain the preferred local-development
    /// source; these fallbacks let the same build run in any environment.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentFallbacks(this IConfigurationBuilder builder)
    {
        var values = new Dictionary<string, string?>();
        AddIfPresent(values, "MAXIO_API_KEY", "Maxio:ApiKey");
        AddIfPresent(values, "MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain");
        AddIfPresent(values, "MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle");

        if (values.Count > 0)
        {
            builder.AddInMemoryCollection(values);
        }

        return builder;
    }

    private static void AddIfPresent(IDictionary<string, string?> values, string environmentVariable, string configurationKey)
    {
        var value = Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            values[configurationKey] = value;
        }
    }
}