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

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>Per-attempt bound on one Maxio HTTP request; the whole-call budget lives in <see cref="SubscriptionService"/>.</summary>
    internal static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Registers Maxio-backed subscription billing. The <c>Maxio</c> configuration section is validated
    /// when the host starts, so missing credentials stop the app instead of failing a shopper's request.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.TryAddSingleton(TimeProvider.System);

        // The configure callback runs once, when the singleton client is first resolved (after the
        // host validated the settings), so a rotated API key takes effect on the next restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            // The client is a singleton holding one HttpClient: recycle pooled connections so DNS
            // changes at the provider are picked up.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<ISubscriptionEnrollmentStore, SubscriptionEnrollmentStore>();
        services.AddScoped<MaxioBillingGateway>();
        services.AddScoped<SubscriptionService>();
        return services;
    }

    internal static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        options.BasicAuth = new BasicAuthCredentials
        {
            // Maxio: the username is the API key and the password is the literal "x".
            Username = settings.ApiKey ?? string.Empty,
            Password = "x",
        };

        options.Environment = ServerEnvironment.Us;
        if (settings.HasBaseUrlOverride)
        {
            // Used verbatim as the API base address.
            options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
        }

        options.Timeout = PerAttemptTimeout;
        // Defaults kept on purpose: POST is not an idempotent method, so the SDK never resends the
        // customer/subscription creates after a timeout, connection failure or 5xx.
        options.Retry = new RetryOptions();
        // Request bodies carry personal data (name, email): never log them. The DI extension supplies
        // the host's ILoggerFactory, which also disables the SDK's environment-variable logger.
        options.Logging = options.Logging with
        {
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false,
        };
    }
}
