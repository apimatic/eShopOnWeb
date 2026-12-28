using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SECTION))
            .ValidateOnStart(); // the host refuses to start with missing/blank settings
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // Options are built once, when the client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
                options.Environment = ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl; // used verbatim
                else
                    options.Server.Production.Us.Site = settings.Subdomain!;
                options.Timeout = TimeSpan.FromSeconds(8); // per attempt; the whole call is bounded by the service budget
                options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<MaxioGate>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
