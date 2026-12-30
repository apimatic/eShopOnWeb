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
    /// <summary>Per-attempt bound on one HTTP exchange with Maxio (the SDK default of 100 s is far too long).</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Registers the Maxio Advanced Billing client and the subscription billing service.
    /// Settings bind from the <c>Maxio:</c> section and are validated when the host starts, so a missing
    /// key stops the app from booting instead of failing the first shopper's request.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);

        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();
        services.AddOptions<MaxioOptions>()
            .Bind(section)
            .ValidateOnStart();

        // The SDK registers its client as a singleton built once, on first resolve; the options below are
        // captured then, so a rotated API key takes effect after a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioOptions>() ?? new MaxioOptions();
                var validation = new MaxioOptionsValidator().Validate(null, settings);
                if (validation.Failed)
                {
                    // Never build an unauthenticated or mis-addressed client.
                    throw new OptionsValidationException(MaxioOptions.SectionName, typeof(MaxioOptions), validation.Failures);
                }

                options.Environment = ServerEnvironment.Us;
                options.Timeout = AttemptTimeout;

                // Maxio's Basic scheme: the API key is the user name and the password is the literal "x".
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!.Trim(),
                    Password = "x",
                };

                if (settings.HasBaseUrlOverride)
                {
                    // Used verbatim as the API base address; the subdomain is not consulted.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                    options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                }

                // Customer payloads carry names and e-mail addresses: never log bodies or headers
                // (Authorization carries the API key). The LoggerFactory is filled from the container by
                // AddMaxioAdvancedBillingClient, which also disarms the SDK's logging environment variable.
                options.Logging = options.Logging with
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a long-lived singleton: recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<KeyedTurns>();
        services.AddSingleton<SubscriptionBillingService>();

        return services;
    }
}
