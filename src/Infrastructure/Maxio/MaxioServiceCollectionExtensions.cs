using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout; the whole-call budget is enforced by the service with a linked token.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(20);

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .ValidateOnStart();   // host refuses to start when a credential/setting is missing or blank

        var section = configuration.GetSection(MaxioOptions.SectionName);

        // The options are read once, when the singleton client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var maxio = section.Get<MaxioOptions>() ?? new MaxioOptions();
            options.BasicAuth = new BasicAuthCredentials { Username = maxio.ApiKey!, Password = "x" };
            options.Timeout = AttemptTimeout;
            options.Retry = new RetryOptions { MaxRetries = 2 };   // SDK never resends POST on 5xx/timeouts
            // Never log request bodies (customer personal data); an explicit factory disables the *_LOG env override.
            options.Logging = options.Logging with { LogRequestBody = false };

            if (!string.IsNullOrWhiteSpace(maxio.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = maxio.BaseUrl!.Trim();   // used verbatim
            }
            else
            {
                options.Server.Production.Us.Site = maxio.Subdomain!.Trim();
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
