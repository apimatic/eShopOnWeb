using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio Advanced Billing as the subscription billing system of record: settings bound from the
    /// <c>Maxio:</c> section and validated at startup (the host refuses to boot without credentials), one
    /// long-lived SDK client, the claim store and <see cref="ISubscriptionBillingService"/>.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();

        // The SDK runs this callback once, when the singleton client is first resolved; settings are therefore
        // captured for the life of the process (a rotated API key takes effect on restart).
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            // The client is a singleton holding one HttpClient forever: recycle pooled connections so DNS changes
            // (provider fail-over) are picked up.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.TryAddSingleton(TimeProvider.System);
        services.AddMemoryCache();
        services.AddScoped<IBillingClaimStore, BillingClaimStore>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    internal static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Validated at startup; a blank key here would mean validation was bypassed — fail loudly, never send unauthenticated.
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        }

        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey,
            Password = "x", // Maxio: the user name is the API key, the password is the literal "x".
        };

        options.Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
        var subdomain = settings.Subdomain!.Trim();
        options.Server.Production.Us.Site = subdomain;
        options.Server.Production.Eu.Site = subdomain;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // Verbatim override of the derived address, on the environment the client resolves.
            var baseUrl = settings.BaseUrl.Trim();
            if (settings.IsEu)
            {
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            else
            {
                options.Server.Production.Us.BaseUrl = baseUrl;
            }
        }

        // Per-attempt bound; whole-call budgets are enforced by MaxioSubscriptionBillingService with a token.
        options.Timeout = TimeSpan.FromSeconds(settings.RequestTimeoutSeconds);

        // Customer creation carries personal data (name, e-mail): never log request bodies. LoggerFactory is filled
        // from the container by AddMaxioAdvancedBillingClient, which also disarms the SDK's logging env variable.
        options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
    }
}
