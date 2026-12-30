using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MaxioAdvancedBilling; // AddMaxioAdvancedBillingClient extension
using Mx = MaxioAdvancedBilling;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout for one HTTP exchange with Maxio.</summary>
    internal static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing: validated <see cref="MaxioSettings"/>
    /// (host refuses to start when invalid), the SDK client (singleton, built once on first resolution),
    /// and <see cref="ISubscriptionBillingService"/>.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs once, when the client is first resolved. Settings were already validated at startup;
                // re-validate here so a client can never be built from a configuration that changed since.
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                var validation = new MaxioSettingsValidator().Validate(null, settings);
                if (validation.Failed)
                    throw new OptionsValidationException(MaxioSettings.SectionName, typeof(MaxioSettings), validation.Failures);

                ConfigureClientOptions(options, settings);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton holding one HttpClient for the process lifetime:
                // recycle pooled connections so DNS changes on Maxio's side are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<KeyedTurns>();
        services.AddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        services.AddScoped<BillingCallerResolver>();
        return services;
    }

    internal static void ConfigureClientOptions(Mx.MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // HTTP Basic: the API key is the username and the password is the literal "x".
        options.BasicAuth = new Mx.Core.Authentication.Basic.BasicAuthCredentials
        {
            Username = settings.ApiKey!.Trim(),
            Password = "x",
        };

        options.Timeout = PerAttemptTimeout;

        // Request/response bodies carry shopper PII (name, email): never log them. The LoggerFactory is filled from
        // the container by AddMaxioAdvancedBillingClient, which also keeps the SDK's *_LOG environment switch inert.
        options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };

        // Every in-scope operation resolves through the Production server group. Configure both regional members
        // so the result does not depend on which Environment is selected.
        if (settings.HasBaseUrlOverride)
        {
            var baseUrl = settings.BaseUrl!.Trim();
            options.Server.Production.Us.BaseUrl = baseUrl;
            options.Server.Production.Eu.BaseUrl = baseUrl;
        }
        else
        {
            var site = settings.Subdomain!.Trim();
            options.Server.Production.Us.Site = site;
            options.Server.Production.Eu.Site = site;
        }
    }
}
