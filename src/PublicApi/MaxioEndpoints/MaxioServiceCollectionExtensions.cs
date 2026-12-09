using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Net.Http;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // refuse to start on missing/blank settings

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Environment = settings.ServerEnvironment;
            options.Timeout = TimeSpan.FromSeconds(10);          // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 }; // idempotent verbs only; writes pass MaxRetries = 0
            options.Logging = new LoggingOptions
            {
                // explicit factory: MAXIO_ADVANCED_BILLING_LOG cannot force body logging on
                LoggerFactory = LoggerFactoryHolder.Factory,
                LogRequestBody = false,
            };
            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
            }
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddScoped<MaxioGateway>();
        services.AddScoped<MaxioSubscribeService>();
        return services;
    }
}

internal static class LoggerFactoryHolder
{
    public static ILoggerFactory Factory { get; } = LoggerFactory.Create(b => b.AddConsole().SetMinimumLevel(LogLevel.Warning));
}
