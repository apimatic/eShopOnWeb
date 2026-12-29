using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout of one provider call.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Registers the Maxio client (singleton, options captured once at first resolve - a rotated key needs a restart),
    /// settings validated on start, and the subscription service.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SECTION_NAME))
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs once, when the client is first resolved.
                var settings = new MaxioSettings();
                configuration.GetSection(MaxioSettings.SECTION_NAME).Bind(settings);
                ConfigureOptions(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        services.AddScoped<ISubscriberResolver, IdentitySubscriberResolver>();
        return services;
    }

    public static void ConfigureOptions(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // The Maxio API key is the Basic-auth username, the password is the literal "x".
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
        options.Timeout = AttemptTimeout;               // per attempt; the whole call is bounded in SubscriptionService
        options.Retry = new RetryOptions { MaxRetries = 2 }; // reads; every write passes MaxRetries = 0 per call

        options.Server.Production.Us.Site = settings.Subdomain!;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            options.Server.Production.Us.BaseUrl = settings.BaseUrl!; // verbatim override

        // Request bodies carry customer name/email: never log them, and ignore MAXIO_ADVANCED_BILLING_LOG.
        options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
    }
}
