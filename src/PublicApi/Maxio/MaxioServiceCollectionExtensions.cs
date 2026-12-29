using System;
using System.Collections.Generic;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Maps the conventional MAXIO_* environment variable names onto the Maxio: keys when the
    /// key is not configured by another source (user-secrets, appsettings, Maxio__* variables).
    /// </summary>
    public static void AddMaxioEnvironmentAliases(this IConfigurationBuilder configuration)
    {
        var current = configuration.Build();
        var aliases = new Dictionary<string, string?>();
        void Alias(string env, string key)
        {
            var value = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(current[key]))
                aliases[key] = value;
        }
        Alias("MAXIO_API_KEY", "Maxio:ApiKey");
        Alias("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain");
        Alias("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle");
        if (aliases.Count > 0)
            configuration.AddInMemoryCollection(aliases);
    }

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateDataAnnotations()
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey) && !string.IsNullOrWhiteSpace(s.Subdomain)
                           && !string.IsNullOrWhiteSpace(s.ProductFamilyHandle),
                "Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle must all be configured.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Built once, when the singleton client is first resolved: a rotated key needs a restart.
                var settings = new MaxioSettings();
                configuration.GetSection(MaxioSettings.SectionName).Bind(settings);

                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(Math.Max(1, settings.AttemptTimeoutSeconds));
                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
                // Request/response bodies carry customer PII: keep body logging off and bind our own factory
                // (the DI extension fills LoggerFactory from the container; the *_LOG env var is then ignored).
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
