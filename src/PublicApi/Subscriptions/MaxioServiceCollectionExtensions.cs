using System;
using System.Net.Http;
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
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart(); // host refuses to start when a setting is missing

        // The client is a singleton: options are captured once when it is first resolved,
        // so a rotated key needs a process restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Production.Us.BaseUrl = s.BaseUrl!;
                else
                    options.Server.Production.Us.Site = s.Subdomain!;
                options.Timeout = TimeSpan.FromSeconds(20); // per attempt; the whole call is bounded in SubscriptionService
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
