using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bridges the provisioning environment variables into the "Maxio" configuration section so
/// the app runs with credentials supplied through the environment (no values are stored in
/// this repository). When an environment variable is set it takes precedence over
/// appsettings/user-secrets values for the same key, mirroring the standard ASP.NET Core
/// configuration precedence (environment variables override user secrets).
/// </summary>
/// <remarks>
/// The .NET default environment-variable provider only maps double-underscore names
/// (MAXIO__APIKEY) to section keys (Maxio:ApiKey); the provisioning environment uses
/// single-underscore names (MAXIO_API_KEY), so the mapping below is explicit.
/// </remarks>
public static class MaxioEnvironmentOverrides
{
    private static readonly (string ConfigKey, string EnvironmentVariable)[] Mappings =
    [
        ("Maxio:ApiKey", "MAXIO_API_KEY"),
        ("Maxio:Subdomain", "MAXIO_SITE_SUBDOMAIN"),
        ("Maxio:ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY"),
        ("Maxio:BaseUrl", "MAXIO_BASE_URL"),
    ];

    /// <summary>
    /// Adds an in-memory configuration source carrying Maxio values from the environment.
    /// Variables that are unset leave the corresponding configuration key untouched, so
    /// user-secrets/appsettings values remain effective.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentOverrides(this IConfigurationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var (configKey, environmentVariable) in Mappings)
        {
            var value = Environment.GetEnvironmentVariable(environmentVariable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                overrides[configKey] = value.Trim();
            }
        }

        if (overrides.Count > 0)
        {
            builder.AddInMemoryCollection(overrides);
        }

        return builder;
    }
}