using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The client is a singleton built on first resolution: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey ?? "", Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded in the service
                var us = options.Server.Production.Us;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    us.BaseUrl = s.BaseUrl!;
                else
                    us.Site = s.Subdomain ?? "";
                // Request bodies carry customer name/e-mail: never log them.
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<MaxioSubscriptionService>();
        return services;
    }
}
