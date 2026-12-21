using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // fail fast: host refuses to start without credentials
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            // Options are captured once when the client is first resolved: rotating the key needs a restart.
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Environment = ServerEnvironment.Us;
            options.Server.Production.Us.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!; // verbatim override
            options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);
            options.Retry = new RetryOptions { MaxRetries = 2 }; // reads; writes pass MaxRetries = 0 per call
            // Bodies carry customer PII: body logging stays off (default).
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<MaxioSubscriptionService>();
        return services;
    }
}
