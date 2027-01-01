using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System;
using System.Net.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio subscription billing. Refuses to start when required settings are missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioOptions.SECTION).Get<MaxioOptions>() ?? new MaxioOptions();
        settings.Validate();   // fail fast: throws at host build, naming the missing key
        services.AddSingleton<IOptions<MaxioOptions>>(Options.Create(settings));

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = ServerEnvironment.Us;
            // Settings are captured once, when the client is first resolved: a rotated key needs a restart.
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
            else
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            options.Timeout = TimeSpan.FromSeconds(10);   // per attempt; the whole call is bounded in SubscriptionService
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<InFlight>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
