using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public static void AddEnvironmentFallback(ConfigurationManager configuration)
    {
        var section = configuration.GetSection(SectionName);
        var values = new Dictionary<string, string?>();

        Map("MAXIO_API_KEY", nameof(ApiKey));
        Map("MAXIO_SITE_SUBDOMAIN", nameof(Subdomain));
        Map("MAXIO_DEFAULT_PRODUCT_FAMILY", nameof(ProductFamilyHandle));
        Map("MAXIO_BASE_URL", nameof(BaseUrl));

        if (values.Count > 0)
        {
            configuration.AddInMemoryCollection(values);
        }

        void Map(string environmentVariable, string key)
        {
            if (!string.IsNullOrWhiteSpace(section[key]))
            {
                return;
            }

            var value = Environment.GetEnvironmentVariable(environmentVariable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                values[$"{SectionName}:{key}"] = value;
            }
        }
    }
}
