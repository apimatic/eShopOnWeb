using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Maps the Maxio environment variables onto the "Maxio:" configuration section so the same
/// build works from user-secrets (local dev), environment variables (containers/CI), or both.
/// An explicitly configured value always wins over the environment variable.
/// </summary>
public static class MaxioConfigurationExtensions
{
    private static readonly (string EnvironmentVariable, string ConfigKey)[] s_mapping =
    {
        ("MAXIO_API_KEY", "Maxio:ApiKey"),
        ("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain"),
        ("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle"),
        ("MAXIO_ENVIRONMENT", "Maxio:Environment"),
    };

    public static IConfigurationManager ApplyMaxioEnvironmentVariableOverrides(this IConfigurationManager configuration)
    {
        if (configuration == null)
        {
            throw new ArgumentNullException(nameof(configuration));
        }

        foreach (var (environmentVariable, configKey) in s_mapping)
        {
            var value = Environment.GetEnvironmentVariable(environmentVariable);
            if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(configuration[configKey]))
            {
                configuration[configKey] = value;
            }
        }

        return configuration;
    }
}