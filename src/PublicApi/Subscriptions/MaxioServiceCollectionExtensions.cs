using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SECTION))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The callback runs once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>()!;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded by the service
                if (settings.HasBaseUrl)
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();
                else
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
