using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and subscription service from the "Maxio:" section. Throws at startup (naming the
    /// missing keys, never their values) when the configuration is incomplete, so a bad deployment never boots.
    /// The options are captured once when the client is first resolved: a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);
        var settings = section.Get<MaxioOptions>() ?? new MaxioOptions();
        var problems = settings.Validate();
        if (problems.Length > 0)
            throw new InvalidOperationException("Maxio configuration is invalid: " + string.Join("; ", problems) +
                ". Set it via user-secrets or the host's configuration.");

        services.Configure<MaxioOptions>(section);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                // One of the two address sources; BaseUrl, when set, is used verbatim.
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                else
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                options.Timeout = TimeSpan.FromSeconds(10);               // per attempt
                options.Retry = new RetryOptions { MaxRetries = 2 };      // reads; writes pass retries-off per call
                options.Logging = new LoggingOptions
                {
                    LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<Turns>();
        services.AddSingleton<MaxioSubscriptionService>();
        return services;
    }
}
