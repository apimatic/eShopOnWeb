using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client (singleton, built once) and the billing services.
    /// Throws at startup when a required setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or environment before starting the app.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or environment before starting the app.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Set it via user-secrets or environment before starting the app.");

        ServerEnvironment environment;
        if (settings.Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase))
            environment = ServerEnvironment.Us;
        else if (settings.Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase))
            environment = ServerEnvironment.Eu;
        else
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");

        services.AddSingleton(settings);
        services.AddHttpClient(nameof(MaxioAdvancedBillingClient), c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(sp =>
        {
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = environment,
                Timeout = TimeSpan.FromSeconds(30), // per attempt; the gateway bounds the whole call
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                // Explicit factory: keeps MAXIO_ADVANCED_BILLING_LOG=trace from forcing request-body logging on.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance,
                    LogRequestBody = false
                }
            };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Verbatim override of the API base address.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(MaxioAdvancedBillingClient));
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddSingleton<MaxioGateway>();
        services.AddScoped<WriteClaims>();
        services.AddScoped<BillingService>();
        return services;
    }
}
