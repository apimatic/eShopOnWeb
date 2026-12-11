using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout for one Maxio HTTP attempt. The whole endpoint request is bounded by
    /// <see cref="MaxioSubscriptionBillingService.RequestBudget"/>.</summary>
    public static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing. Settings are bound from the
    /// <c>Maxio:</c> section and validated when the host starts: a missing or blank required value stops the
    /// app from booting instead of failing the first request.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();

        // The configure callback runs once, when the client is first resolved; the options are captured in the
        // singleton client, so a rotated API key takes effect after a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                var validation = new MaxioSettingsValidator().Validate(null, settings);
                if (validation.Failed)
                {
                    throw new OptionsValidationException(MaxioSettings.SectionName, typeof(MaxioSettings), validation.Failures);
                }

                ConfigureClient(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton holding one HttpClient: recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    /// <summary>Applies validated settings to the SDK options. Exposed for tests.</summary>
    public static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey!.Trim(),
            Password = "x", // Maxio: the username is the API key, the password is the literal "x".
        };

        options.Timeout = PerAttemptTimeout;

        // Server node: set it on the environment the client is constructed with, before construction.
        if (settings.IsEuRegion)
        {
            options.Environment = ServerEnvironment.Eu;
            if (settings.HasBaseUrlOverride)
            {
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl!.Trim();
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            }
        }
        else
        {
            options.Environment = ServerEnvironment.Us;
            if (settings.HasBaseUrlOverride)
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            }
        }

        // Request bodies carry a shopper's name and e-mail: never log them. (LoggerFactory is filled from the
        // container by AddMaxioAdvancedBillingClient, which also keeps the SDK's log environment variable inert.)
        options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
    }
}
