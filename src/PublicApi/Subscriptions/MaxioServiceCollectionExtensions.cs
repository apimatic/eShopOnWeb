using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client (singleton) and the subscription service. Fails host start when
    /// Maxio configuration is missing. A rotated API key needs a process restart (options are captured once).
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = ServerEnvironment.Us;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);

            var us = options.Server.Production.Us;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                us.BaseUrl = settings.BaseUrl!.Trim();
            else
                us.Site = settings.Subdomain!.Trim();

            // Request bodies carry customer PII: never log them.
            options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<SubscriptionService>();
        return services;
    }
}
