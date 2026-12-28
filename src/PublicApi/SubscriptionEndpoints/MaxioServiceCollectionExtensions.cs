using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Binds the "Maxio" section, refuses to start when it is unusable, registers client + service.</summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.CONFIG_NAME);
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // fail fast: startup, not first request
        services.Configure<MaxioSettings>(section);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials
            {
                Username = settings.ApiKey!,
                Password = "x"
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl; // verbatim override
            else
                options.Server.Production.Us.Site = settings.Subdomain!;
            options.Timeout = TimeSpan.FromSeconds(25);                   // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 };          // SDK resends only GET/DELETE on 5xx; never POST
            options.Logging = options.Logging with { LogRequestBody = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<Converge>();
        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
