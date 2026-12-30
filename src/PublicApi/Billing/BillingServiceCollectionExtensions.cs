using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio-backed subscription billing. Settings bind from the <c>Maxio:</c> section and are validated
    /// at startup: the host refuses to start when a required setting is missing.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();

        // The SDK registers its client as a singleton whose options are built once, on first resolution
        // (so a rotated API key takes effect after a restart).
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                ConfigureClient(options, settings);
            })
            // The client and its HttpClient live for the process: recycle pooled connections so DNS changes apply.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        services.AddScoped<ISubscriberResolver, SubscriberResolver>();
        return services;
    }

    /// <summary>Applies <see cref="MaxioSettings"/> to the SDK options (credentials, server, timeouts, logging).</summary>
    public static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Credentials set in code, so the SDK's own MAXIO_ADVANCED_BILLING_BASIC_AUTH_* variables are never consulted.
        // Maxio Basic auth: the API key is the username and the password is the literal "x".
        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey?.Trim() ?? string.Empty,
            Password = "x",
        };

        options.Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // Verbatim override, applied to every environment node so it holds whichever environment is selected.
            var baseUrl = settings.BaseUrl.Trim();
            options.Server.Production.Us.BaseUrl = baseUrl;
            options.Server.Production.Eu.BaseUrl = baseUrl;
        }
        else
        {
            var site = settings.Subdomain?.Trim() ?? string.Empty;
            options.Server.Production.Us.Site = site;
            options.Server.Production.Eu.Site = site;
        }

        options.Timeout = settings.AttemptTimeout;
        options.Retry = new RetryOptions { MaxRetries = settings.MaxRetries };

        // Customer names and emails travel in request bodies: never log bodies or headers.
        options.Logging = options.Logging with
        {
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false,
        };
    }
}
