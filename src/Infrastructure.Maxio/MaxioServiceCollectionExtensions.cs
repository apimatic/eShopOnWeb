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

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ISubscriptionBillingService"/> on top of Maxio Advanced Billing. The host must also
    /// register an <see cref="IBillingClaimStore"/>. The host refuses to start on incomplete settings.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>().Bind(section).ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new BillingTimings());

        // The callback runs once, when the singleton client is first resolved. A rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options => Configure(options, section.Get<MaxioSettings>() ?? new MaxioSettings()))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client lives as long as the process, so pooled connections must expire to pick up DNS changes.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<MaxioGateway>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Maxio's basic auth takes the API key as user name and a constant password.
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

        options.Environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain!;
        }

        // For reads. Writes override both per call, see MaxioGateway.
        options.Timeout = TimeSpan.FromSeconds(10);
        options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };

        // Request bodies carry names and email addresses.
        options.Logging = new LoggingOptions { LogRequestBody = false };
    }
}
