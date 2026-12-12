using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.PublicApi.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing. Settings are bound from the
    /// <c>Maxio:</c> section and validated when the host starts: a missing key refuses to boot the app
    /// instead of failing the first shopper's request.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();

        // The SDK client is a singleton built on first resolve; its options are captured then, so a rotated
        // API key takes effect after a process restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                var validation = new MaxioSettingsValidator().Validate(null, settings);
                if (validation.Failed)
                    throw new OptionsValidationException(MaxioSettings.SectionName, typeof(MaxioSettings), validation.Failures);

                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!.Trim(),
                    Password = "x", // Maxio: the username is the API key, the password is the literal "x".
                };

                // Hosting region US; the site is selected by subdomain. Maxio:BaseUrl, when set, replaces the
                // derived host verbatim (set on the environment actually selected, or it would be ignored).
                options.Environment = ServerEnvironment.Us;
                if (settings.HasBaseUrl)
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim().TrimEnd('/');
                else
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();

                options.Timeout = settings.AttemptTimeout;          // per attempt; the total is the service's budget
                options.Retry = new RetryOptions { MaxRetries = 2 }; // POSTs are not added to IdempotentMethods

                // Customer bodies carry personal data: never log request bodies. The container's
                // ILoggerFactory is filled in by the SDK registration, which also disarms the
                // MAXIO_ADVANCED_BILLING_LOG environment switch.
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK keeps one HttpClient for the process lifetime: recycle pooled connections so DNS
                // changes on Maxio's side are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<SiteCollectionMethod>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }
}
