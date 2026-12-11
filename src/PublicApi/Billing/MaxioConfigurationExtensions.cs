using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioConfigurationExtensions
{
    /// <summary>
    /// The deployment-provided environment variables and the <c>Maxio:</c> keys they feed.
    /// .NET does not map these names onto the section by itself.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> EnvironmentVariableMap = new Dictionary<string, string>
    {
        ["MAXIO_API_KEY"] = $"{MaxioSettings.SectionName}:{nameof(MaxioSettings.ApiKey)}",
        ["MAXIO_SITE_SUBDOMAIN"] = $"{MaxioSettings.SectionName}:{nameof(MaxioSettings.Subdomain)}",
        ["MAXIO_DEFAULT_PRODUCT_FAMILY"] = $"{MaxioSettings.SectionName}:{nameof(MaxioSettings.ProductFamilyHandle)}",
    };

    /// <summary>
    /// Adds the MAXIO_* environment variables as <c>Maxio:</c> configuration keys. Added after the default sources,
    /// so a set variable overrides user-secrets/appsettings; an unset or blank one leaves them in place.
    /// <c>Maxio:BaseUrl</c> is set through standard configuration (e.g. user-secrets or <c>Maxio__BaseUrl</c>).
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentVariables(this IConfigurationBuilder builder)
    {
        var values = new Dictionary<string, string?>();
        foreach (var (variable, key) in EnvironmentVariableMap)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                values[key] = value;
            }
        }

        return builder.AddInMemoryCollection(values);
    }
}
