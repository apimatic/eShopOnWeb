using System;
using System.Collections.Generic;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>
    /// Maps the sandbox environment variables onto the Maxio configuration section. Values
    /// come from the process environment only; nothing is stored in the repository.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentVariables(this IConfigurationBuilder builder)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        Map(values, "MAXIO_API_KEY", $"{MaxioOptions.SectionName}:ApiKey");
        Map(values, "MAXIO_SITE_SUBDOMAIN", $"{MaxioOptions.SectionName}:Subdomain");
        Map(values, "MAXIO_DEFAULT_PRODUCT_FAMILY", $"{MaxioOptions.SectionName}:ProductFamilyHandle");

        // BaseUrl is an optional override: MAXIO_BASE_URL is a convenient way to supply it,
        // but the documented configuration key remains Maxio:BaseUrl (e.g. user-secrets).
        Map(values, "MAXIO_BASE_URL", $"{MaxioOptions.SectionName}:BaseUrl");

        return builder.AddInMemoryCollection(values);
    }

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Configure(options =>
            {
                // Environment is intentionally not a Maxio: config key; it comes from the
                // sandbox env var and selects a spec-declared server template.
                options.Environment = configuration["MAXIO_ENVIRONMENT"] ?? "US";
            });

        services.AddHttpClient<IMaxioClient, MaxioClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;

            if (string.IsNullOrWhiteSpace(options.ApiKey))
            {
                throw new InvalidOperationException("Maxio:ApiKey is not configured.");
            }

            var baseUrl = options.ResolveBaseUrl();
            client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x")));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }

    private static void Map(IDictionary<string, string?> values, string environmentVariable, string configurationKey)
    {
        var value = Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            values[configurationKey] = value;
        }
    }
}
