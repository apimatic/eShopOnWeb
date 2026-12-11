using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Registers Maxio subscription billing. Throws at startup when the Maxio: settings are unusable.</summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // fail fast: host refuses to start, naming the key never the value

        services.AddSingleton(Options.Create(settings));
        services.AddSingleton<Converge>();
        // Built once; a rotated key takes effect on restart.
        services.AddSingleton(sp =>
        {
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                // Per attempt; the whole-call bound is the service's budget token.
                Timeout = TimeSpan.FromSeconds(10),
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            else
                options.Server.Production.Us.Site = settings.Subdomain!;
            // Explicit factory: request lines are logged, bodies (customer PII) never are.
            options.Logging = options.Logging with { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() };

            var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            return new MaxioAdvancedBillingClient(http, options);
        });
        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
