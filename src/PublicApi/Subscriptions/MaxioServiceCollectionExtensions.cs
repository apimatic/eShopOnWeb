using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and the subscription service. Throws at startup when configuration is unusable.
    /// The client captures its options once, so a rotated key needs a process restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.CONFIG_NAME);
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        services.Configure<MaxioSettings>(section);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;

                options.Timeout = TimeSpan.FromSeconds(10);            // per attempt
                options.Retry = new RetryOptions { MaxRetries = 2 };
                // Customer data travels in request bodies: never log them.
                options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<Converge>();
        services.AddScoped<SubscriptionService>();
        return services;
    }
}
