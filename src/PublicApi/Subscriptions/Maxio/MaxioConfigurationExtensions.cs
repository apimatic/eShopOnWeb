using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

/// <summary>
/// Maps the MAXIO_* environment variables onto the "Maxio:" configuration section so the
/// integration works in any environment (environment variables, user-secrets in Development,
/// or explicit configuration). Only variable/secret names are referenced here — never values.
/// </summary>
public static class MaxioConfigurationExtensions
{
    public static IConfigurationBuilder AddMaxioEnvironmentOverrides(this IConfigurationBuilder builder)
    {
        var values = new Dictionary<string, string?>();

        void Map(string environmentVariable, string configurationKey)
        {
            var value = System.Environment.GetEnvironmentVariable(environmentVariable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                values[configurationKey] = value;
            }
        }

        Map("MAXIO_API_KEY", $"{MaxioOptions.SectionName}:ApiKey");
        Map("MAXIO_SITE_SUBDOMAIN", $"{MaxioOptions.SectionName}:Subdomain");
        Map("MAXIO_DEFAULT_PRODUCT_FAMILY", $"{MaxioOptions.SectionName}:ProductFamilyHandle");
        Map("MAXIO_BASE_URL", $"{MaxioOptions.SectionName}:BaseUrl");

        return builder.AddInMemoryCollection(values);
    }
}