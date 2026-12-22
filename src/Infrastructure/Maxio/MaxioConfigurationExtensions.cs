using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maps the provisioned Maxio environment variables onto the <c>Maxio:</c> configuration keys
/// the integration binds. The .NET environment-variable provider only recognises the
/// <c>SECTION__KEY</c> (double underscore) convention, so these single-underscore names have to
/// be translated explicitly.
/// <para>
/// Only the variable <em>names</em> appear here; no values are stored anywhere in the repository.
/// Supply them as environment variables or through .NET user-secrets.
/// </para>
/// </summary>
public static class MaxioConfigurationExtensions
{
    private static readonly (string EnvironmentVariable, string ConfigurationKey)[] Mapping =
    {
        ("MAXIO_API_KEY", $"{MaxioOptions.SectionName}:ApiKey"),
        ("MAXIO_SITE_SUBDOMAIN", $"{MaxioOptions.SectionName}:Subdomain"),
        ("MAXIO_DEFAULT_PRODUCT_FAMILY", $"{MaxioOptions.SectionName}:ProductFamilyHandle"),
        ("MAXIO_BASE_URL", $"{MaxioOptions.SectionName}:BaseUrl"),
    };

    /// <summary>
    /// Adds the Maxio environment variables to the configuration pipeline, overriding any value
    /// already present for the same configuration key.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentVariables(this IConfigurationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (environmentVariable, configurationKey) in Mapping)
        {
            var value = Environment.GetEnvironmentVariable(environmentVariable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                values[configurationKey] = value;
            }
        }

        if (values.Count > 0)
        {
            builder.AddInMemoryCollection(values);
        }

        return builder;
    }
}