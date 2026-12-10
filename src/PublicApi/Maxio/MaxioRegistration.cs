using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioRegistration
{
    private const string HTTP_CLIENT = "MaxioAdvancedBilling.PublicApi";

    /// <summary>Validates settings at startup (host refuses to start when one is missing) and registers one long-lived client.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration);

        services.AddHttpClient(HTTP_CLIENT, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton(sp =>
        {
            var eu = string.Equals(settings.Environment!.Trim(), "eu", StringComparison.OrdinalIgnoreCase);
            var options = new MaxioAdvancedBillingClientOptions
            {
                // The username is the API key, the password is the constant "x" (provider's Basic-auth convention).
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" },
                Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us,
                Timeout = TimeSpan.FromSeconds(15),
                Retry = new RetryOptions { MaxRetries = 2 },
                // Explicit factory: bodies are never logged and MAXIO_ADVANCED_BILLING_LOG cannot switch that on.
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() },
            };
            if (eu) options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            else options.Server.Production.Us.Site = settings.Subdomain!.Trim();

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                if (eu) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                else options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HTTP_CLIENT);
            return new MaxioAdvancedBillingClient(http, options);
        });
        services.AddSingleton<Converge>();
        services.AddScoped<BillingService>();
        return services;
    }
}
