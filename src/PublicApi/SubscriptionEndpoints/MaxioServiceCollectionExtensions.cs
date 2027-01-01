using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout of the Maxio client (writes get exactly one attempt).</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .ValidateOnStart(); // the host refuses to start with a missing/blank setting

        // The callback runs once, when the client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var maxio = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>() ?? new MaxioOptions();
                options.Environment = ServerEnvironment.Us;
                options.Timeout = AttemptTimeout;
                options.BasicAuth = new BasicAuthCredentials { Username = maxio.ApiKey!, Password = "x" };
                if (!string.IsNullOrWhiteSpace(maxio.BaseUrl))
                    options.Server.Production.Us.BaseUrl = maxio.BaseUrl!.Trim(); // verbatim override
                else
                    options.Server.Production.Us.Site = maxio.Subdomain!.Trim();
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<SubscriptionService>();
        return services;
    }
}
