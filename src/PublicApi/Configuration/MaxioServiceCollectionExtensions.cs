using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.PublicApi.Services;

namespace Microsoft.eShopWeb.PublicApi.Configuration;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptionIntegration(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var effectiveConfiguration = BuildEffectiveConfiguration(configuration);

        services.AddOptions<MaxioOptions>()
            .Bind(effectiveConfiguration.GetSection(MaxioOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Subdomain), "Maxio:Subdomain is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(o => string.IsNullOrWhiteSpace(o.BaseUrl) || IsAbsoluteHttpUrl(o.BaseUrl),
                "Maxio:BaseUrl must be an absolute http or https URL.")
            .ValidateOnStart();

        var serverEnvironment = ResolveServerEnvironment(effectiveConfiguration);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var maxio = effectiveConfiguration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>()
                ?? new MaxioOptions();

            options.Environment = serverEnvironment;
            options.BasicAuth = new BasicAuthCredentials
            {
                Username = maxio.ApiKey,
                Password = "x"
            };
            options.Timeout = TimeSpan.FromSeconds(10);
            options.Server.Production.Us.Site = maxio.Subdomain;
            options.Server.Production.Eu.Site = maxio.Subdomain;

            if (!string.IsNullOrWhiteSpace(maxio.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = maxio.BaseUrl;
                options.Server.Production.Eu.BaseUrl = maxio.BaseUrl;
            }

            var defaults = new LoggingOptions();
            options.Logging = new LoggingOptions
            {
                LogRequestHeaders = false,
                LogResponseHeaders = false,
                LogRequestBody = false,
                RedactedKeys = defaults.RedactedKeys
                    .Concat(["email", "first_name", "last_name", "reference"])
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
            };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddHttpContextAccessor();
        services.AddScoped<MaxioUserResolver>();
        services.AddScoped<MaxioCustomerService>();
        services.AddScoped<MaxioSubscriptionService>();
        services.AddHostedService<MaxioUnknownOutcomeSweeper>();

        return services;
    }

    private static IConfiguration BuildEffectiveConfiguration(IConfiguration configuration)
    {
        var fallbacks = new Dictionary<string, string?>();

        AddFallback(configuration, fallbacks, "Maxio:ApiKey", "MAXIO_API_KEY");
        AddFallback(configuration, fallbacks, "Maxio:Subdomain", "MAXIO_SITE_SUBDOMAIN");
        AddFallback(configuration, fallbacks, "Maxio:ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY");
        AddFallback(configuration, fallbacks, "Maxio:BaseUrl", "MAXIO_BASE_URL");

        if (fallbacks.Count == 0)
        {
            return configuration;
        }

        var builder = new ConfigurationBuilder();
        builder.AddConfiguration(configuration);
        builder.AddInMemoryCollection(fallbacks);
        return builder.Build();
    }

    private static void AddFallback(
        IConfiguration configuration,
        IDictionary<string, string?> fallbacks,
        string key,
        string environmentVariable)
    {
        if (!string.IsNullOrWhiteSpace(configuration[key]))
        {
            return;
        }

        var value = configuration[environmentVariable] ?? Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            fallbacks[key] = value;
        }
    }

    private static ServerEnvironment ResolveServerEnvironment(IConfiguration configuration)
    {
        var value = configuration["MAXIO_ENVIRONMENT"]
            ?? configuration["Maxio:Environment"]
            ?? Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");

        return string.Equals(value?.Trim(), "eu", StringComparison.OrdinalIgnoreCase)
            ? ServerEnvironment.Eu
            : ServerEnvironment.Us;
    }

    private static bool IsAbsoluteHttpUrl(string? value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}
