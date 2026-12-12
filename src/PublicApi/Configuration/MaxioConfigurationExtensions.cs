using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;

namespace Microsoft.eShopWeb.PublicApi.Configuration;

public static class MaxioConfigurationExtensions
{
    /// <summary>Environment variables the Maxio credentials are delivered in, and the configuration key each feeds.</summary>
    public static readonly IReadOnlyDictionary<string, string> EnvironmentVariableAliases = new Dictionary<string, string>
    {
        ["MAXIO_API_KEY"] = "Maxio:ApiKey",
        ["MAXIO_SITE_SUBDOMAIN"] = "Maxio:Subdomain",
        ["MAXIO_DEFAULT_PRODUCT_FAMILY"] = "Maxio:ProductFamilyHandle",
        ["MAXIO_ENVIRONMENT"] = "Maxio:Environment",
    };

    /// <summary>
    /// Maps the <c>MAXIO_*</c> environment variables onto the <c>Maxio:</c> keys. The source is inserted just
    /// before the host's own (unprefixed) environment-variable source, so precedence is:
    /// appsettings &lt; user-secrets &lt; MAXIO_* variables &lt; <c>Maxio__*</c> variables &lt; command line.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentVariableAliases(this IConfigurationBuilder builder)
    {
        var source = new MaxioEnvironmentAliasSource();
        var environmentSourceIndex = builder.Sources
            .Select((s, i) => (Source: s, Index: i))
            .Where(x => x.Source is EnvironmentVariablesConfigurationSource env && string.IsNullOrEmpty(env.Prefix))
            .Select(x => (int?)x.Index)
            .FirstOrDefault();

        if (environmentSourceIndex is int index)
        {
            builder.Sources.Insert(index, source);
        }
        else
        {
            builder.Add(source);
        }

        return builder;
    }

    private sealed class MaxioEnvironmentAliasSource : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new MaxioEnvironmentAliasProvider();
    }

    private sealed class MaxioEnvironmentAliasProvider : ConfigurationProvider
    {
        public override void Load()
        {
            var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (variable, key) in EnvironmentVariableAliases)
            {
                var value = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    data[key] = value;
                }
            }
            Data = data;
        }
    }
}
