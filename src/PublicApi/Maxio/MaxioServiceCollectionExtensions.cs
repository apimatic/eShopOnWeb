using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs once, at first resolution. The SDK's own env-var fallback is never the supply path.
                var s = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();
                options.Environment = ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" }; // "x" is Maxio's documented password half
                options.Server.Production.Us.Site = s.Subdomain!;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Production.Us.BaseUrl = s.BaseUrl; // verbatim override
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt
                options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };
                // request bodies carry customer PII: Logging.LogRequestBody stays at its default (off)
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<IMaxioSubscriptionGateway, MaxioSubscriptionGateway>();
        return services;
    }
}
