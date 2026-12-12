using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioConfigurationExtensions
{
    /// <summary>
    /// Environment variables that, when present, feed the <c>Maxio:</c> keys.
    /// </summary>
    private static readonly (string Variable, string Key)[] Aliases =
    {
        ("MAXIO_API_KEY", "Maxio:ApiKey"),
        ("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain"),
        ("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle"),
    };

    /// <summary>
    /// Maps the platform's <c>MAXIO_*</c> environment variables onto the <c>Maxio:</c> configuration
    /// keys at the LOWEST precedence, so appsettings, user-secrets and <c>Maxio__*</c> variables all
    /// override them. Values are held in memory only.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentAliases(this IConfigurationBuilder builder)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (variable, key) in Aliases)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                values[key] = value;
            }
        }

        if (values.Count > 0)
        {
            builder.Sources.Insert(0, new MemoryConfigurationSource { InitialData = values });
        }
        return builder;
    }
}
