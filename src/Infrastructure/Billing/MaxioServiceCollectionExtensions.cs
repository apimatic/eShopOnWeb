using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    // Maxio takes the API key as the user name of HTTP Basic; the password is this documented constant.
    private const string BasicAuthPassword = "x";

    /// <summary>
    /// Registers <see cref="ISubscriptionBillingService"/> on top of Maxio Advanced Billing. The host
    /// refuses to start when the <c>Maxio</c> configuration section is incomplete.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var timings = new BillingTimings();

        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(timings);

        // The callback runs once, when the client is first resolved: a new API key needs a restart.
        services.AddMaxioAdvancedBillingClient(options => Configure(options, configuration, timings))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client lives as long as the process; recycling connections makes it notice DNS changes.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<MaxioGateway>();
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<ClaimedWriter>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, IConfiguration configuration, BillingTimings timings)
    {
        var settings = configuration.GetRequiredSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>()!;

        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey!.Trim(),
            Password = BasicAuthPassword
        };

        options.Environment = ServerEnvironment.Us;
        if (settings.HasBaseUrl)
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
        }

        // Applies to reads. Writes override both on the call: see MaxioGateway.
        options.Timeout = timings.ReadAttempt;
        options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };

        // Request bodies carry the shopper's name and email.
        options.Logging = new LoggingOptions { LogRequestBody = false };
    }
}
