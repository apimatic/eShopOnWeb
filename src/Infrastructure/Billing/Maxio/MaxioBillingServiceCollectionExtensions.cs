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

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing. Settings bind from the <c>Maxio:</c>
    /// section and are validated when the host starts, so a missing credential stops the app from booting
    /// instead of failing the first shopper's request.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        // The SDK runs this callback once, when the singleton client is first resolved; a rotated API key
        // therefore takes effect after a process restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                var validation = new MaxioSettingsValidator().Validate(null, settings);
                if (validation.Failed) throw new OptionsValidationException(MaxioSettings.SectionName, typeof(MaxioSettings), validation.Failures);

                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Environment = ServerEnvironment.Us;
                if (settings.HasBaseUrlOverride)
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();   // used verbatim
                else
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();    // https://{site}.chargify.com

                options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds); // per attempt; the per-request budget lives in the service
                options.Retry = new RetryOptions { MaxRetries = 2 };
                // Request bodies carry shopper PII (name, email): never log them.
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5), // the SDK client is a singleton: keep DNS fresh
            });

        services.TryAddSingleton<KeyedTurns>();
        services.TryAddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }
}
