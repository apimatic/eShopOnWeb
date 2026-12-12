using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;

namespace Microsoft.eShopWeb.PublicApi;

public static class MaxioConfigurationExtensions
{
    /// <summary>
    /// Environment variables the Maxio credentials are delivered in, and the <c>Maxio:</c> keys they feed.
    /// Only the names live here — values are read from the process environment at startup.
    /// </summary>
    private static readonly (string Variable, string Key)[] Aliases =
    {
        ("MAXIO_API_KEY", "Maxio:ApiKey"),
        ("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain"),
        ("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle"),
        ("MAXIO_ENVIRONMENT", "Maxio:Environment"),
        ("MAXIO_BASE_URL", "Maxio:BaseUrl"),
    };

    /// <summary>
    /// Maps the <c>MAXIO_*</c> environment variables onto their <c>Maxio:</c> configuration keys, at the
    /// LOWEST precedence: any value set through appsettings, user-secrets or <c>Maxio__*</c> environment
    /// variables wins over it.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentVariableAliases(this IConfigurationBuilder builder)
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (variable, key) in Aliases)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                data[key] = value;
            }
        }

        if (data.Count > 0)
        {
            builder.Sources.Insert(0, new MemoryConfigurationSource { InitialData = data });
        }

        return builder;
    }
}
