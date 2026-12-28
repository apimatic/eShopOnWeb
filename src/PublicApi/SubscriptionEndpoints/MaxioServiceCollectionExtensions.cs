using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);

        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();
        services.AddOptions<MaxioOptions>().Bind(section).ValidateOnStart();   // host refuses to boot on missing config

        // The options object is built once, when the singleton client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(o =>
        {
            var cfg = section.Get<MaxioOptions>() ?? new MaxioOptions();
            o.BasicAuth = new BasicAuthCredentials { Username = cfg.ApiKey!, Password = "x" };
            o.Timeout = TimeSpan.FromSeconds(30);            // per ATTEMPT; whole-call bound is SubscriptionService's budget
            o.Retry = new RetryOptions { MaxRetries = 2 };
            o.Server.Production.Us.Site = cfg.Subdomain!;
            o.Server.Production.Eu.Site = cfg.Subdomain!;
            if (!string.IsNullOrWhiteSpace(cfg.BaseUrl))
            {
                o.Server.Production.Us.BaseUrl = cfg.BaseUrl;  // verbatim override
                o.Server.Production.Eu.BaseUrl = cfg.BaseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<Converge>();
        services.AddSingleton<MaxioGate>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
