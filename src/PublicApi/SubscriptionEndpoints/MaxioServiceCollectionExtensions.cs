using System;
using System.Net.Http;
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
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SECTION))
            .ValidateOnStart(); // host refuses to start when a credential/setting is missing

        // One long-lived client, options built once on first resolve (secret rotation needs a restart).
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var s = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
            options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Production.Us.BaseUrl = s.BaseUrl!;
            else
                options.Server.Production.Us.Site = s.Subdomain!;
            options.Timeout = TimeSpan.FromSeconds(15);            // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 };    // reads only; writes pass retries-off options
            // Request bodies carry customer personal data: never log them. LoggerFactory is filled from DI,
            // so the MAXIO_ADVANCED_BILLING_LOG env var is not armed.
            options.Logging = options.Logging with { LogRequestBody = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
