using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioBillingDependencies
{
    /// <summary>One attempt at one Maxio call. The SDK default (100 s) is far too long for a request path.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Retries for reads only; the two writes are always sent with retries off (see the gateway).</summary>
    private const int ReadRetries = 2;

    /// <summary>The password half of Maxio's HTTP Basic credential is the fixed literal "x"; the API key is the secret.</summary>
    private const string BasicAuthPassword = "x";

    /// <summary>
    /// Registers recurring-subscription billing backed by Maxio Advanced Billing: validated settings,
    /// the SDK client, the gateway, the claim store and the subscription service.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart(); // fail at boot, not on the first request

        // The callback runs once, when the singleton client is first resolved, and the client captures
        // what it builds here: a rotated API key takes effect on the next process start.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();

                // Only the selected environment's server options are read, so both settings below go on Us.
                options.Environment = ServerEnvironment.Us;
                if (settings.HasBaseUrl)
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                }

                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!,
                    Password = BasicAuthPassword
                };

                options.Timeout = AttemptTimeout;
                options.Retry = new RetryOptions { MaxRetries = ReadRetries };
                // Request bodies carry the shopper's name and e-mail: never log them. LoggerFactory is
                // left for the SDK to fill from the host, which also keeps its log environment variable inert.
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            // The SDK client is a singleton holding one HttpClient for the life of the process; recycling
            // pooled connections is what lets it notice a DNS change at the provider.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new SubscriptionServiceOptions());
        services.AddSingleton<ISubscriptionBillingGateway, MaxioBillingGateway>();
        services.AddScoped<IBillingClaimStore, EfBillingClaimStore>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
