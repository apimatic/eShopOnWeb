using System;
using System.Linq;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class SubscriptionBillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers recurring-subscription billing with Maxio Advanced Billing as the system of record.
    /// The host refuses to start when the <c>Maxio:</c> settings are missing or malformed.
    /// </summary>
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var maxioSection = configuration.GetSection(MaxioOptions.SectionName);
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();
        services.AddOptions<MaxioOptions>()
            .Bind(maxioSection)
            .ValidateOnStart();

        var settings = new SubscriptionBillingSettings();
        configuration.GetSection("SubscriptionBilling").Bind(settings);
        services.AddSingleton(settings);
        services.TryAddSingleton(TimeProvider.System);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Runs once, when the client is first resolved; the singleton keeps these values, so a rotated
                // key takes effect on the next process start.
                var maxio = maxioSection.Get<MaxioOptions>() ?? new MaxioOptions();
                var problems = MaxioOptionsValidator.Validate(maxio).ToList();
                if (problems.Count > 0)
                {
                    throw new OptionsValidationException(MaxioOptions.SectionName, typeof(MaxioOptions), problems);
                }

                ConfigureClient(options, maxio);
            })
            // The SDK client is a singleton: recycle pooled connections so DNS changes are picked up.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<ISubscriptionBillingGateway, MaxioBillingGateway>();
        services.AddScoped<ISubscriptionClaimStore, EfSubscriptionClaimStore>();
        services.AddScoped<ISubscriberDirectory, IdentitySubscriberDirectory>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }

    /// <summary>Applies the validated Maxio settings to the SDK client options (also used by tests).</summary>
    public static void ConfigureClient(MaxioAdvancedBillingClientOptions options, MaxioOptions maxio)
    {
        // Credentials are always set in code so the SDK's own environment-variable fallback never supplies a
        // different key. Maxio Basic auth: user name = API key, password = "x".
        options.BasicAuth = new BasicAuthCredentials { Username = maxio.ApiKey!.Trim(), Password = "x" };

        options.Environment = maxio.UsesEuEnvironment ? ServerEnvironment.Eu : ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(maxio.Subdomain))
        {
            options.Server.Production.Us.Site = maxio.Subdomain.Trim();
            options.Server.Production.Eu.Site = maxio.Subdomain.Trim();
        }
        if (!string.IsNullOrWhiteSpace(maxio.BaseUrl))
        {
            // Verbatim override of the derived https://{subdomain}... address.
            options.Server.Production.Us.BaseUrl = maxio.BaseUrl.Trim();
            options.Server.Production.Eu.BaseUrl = maxio.BaseUrl.Trim();
        }

        // Per attempt. The caller-facing budget for a whole request is enforced by SubscriptionService.
        options.Timeout = TimeSpan.FromSeconds(maxio.AttemptTimeoutSeconds);

        // Customer creation carries personal data (name, e-mail): never log bodies or headers. The DI extension
        // assigns the host's ILoggerFactory, which also disarms the SDK's MAXIO_ADVANCED_BILLING_LOG switch.
        options.Logging = options.Logging with
        {
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false,
        };
    }
}
