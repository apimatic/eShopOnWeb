using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioBillingServiceRegistration
{
    private const string MaxioHttpClientName = "MaxioAdvancedBilling";

    public static void MapCredentialEnvironmentVariables(IConfigurationManager configuration)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        AddMapping("MAXIO_API_KEY", "Maxio:ApiKey");
        AddMapping("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain");
        AddMapping("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle");

        if (values.Count > 0)
        {
            configuration.AddInMemoryCollection(values);
        }

        void AddMapping(string environmentKey, string configurationKey)
        {
            var value = configuration[environmentKey];
            if (value is not null)
            {
                values[configurationKey] = value;
            }
        }
    }

    public static void AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioBillingSettings>()
            .Bind(configuration.GetSection(MaxioBillingSettings.SectionName))
            .Validate(settings => settings.IsValid(out _), "Maxio:ApiKey, Maxio:Subdomain, and Maxio:ProductFamilyHandle are required; Maxio:BaseUrl must be an absolute URL when set.")
            .ValidateOnStart();

        var region = GetHostingRegion(configuration["MAXIO_ENVIRONMENT"]);

        services.AddHttpClient(MaxioHttpClientName, client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(serviceProvider =>
        {
            var settings = serviceProvider.GetRequiredService<IOptions<MaxioBillingSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = region,
                BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                },
                Timeout = TimeSpan.FromSeconds(7),
                Retry = new RetryOptions
                {
                    MaxRetries = 2
                },
                Logging = new LoggingOptions
                {
                    LoggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false
                }
            };

            options.Server.Production.Us.Site = settings.Subdomain;
            options.Server.Production.Eu.Site = settings.Subdomain;

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }

            var httpClient = serviceProvider.GetRequiredService<IHttpClientFactory>()
                .CreateClient(MaxioHttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddScoped<SubscriptionBillingService>();
        services.AddHostedService<PendingMaxioClaimReconciliationService>();
    }

    private static ServerEnvironment GetHostingRegion(string? value)
    {
        if (value?.Equals("US", StringComparison.OrdinalIgnoreCase) == true)
        {
            return ServerEnvironment.Us;
        }

        if (value?.Equals("EU", StringComparison.OrdinalIgnoreCase) == true)
        {
            return ServerEnvironment.Eu;
        }

        throw new InvalidOperationException("MAXIO_ENVIRONMENT must be set to US or EU.");
    }
}
