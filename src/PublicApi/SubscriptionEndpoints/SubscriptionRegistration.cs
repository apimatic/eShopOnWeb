using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionRegistration
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);
        services.AddOptions<MaxioOptions>().Bind(section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        // The client is a singleton built once: a rotated key takes effect after a restart.
        services.AddMaxioAdvancedBillingClient(o =>
            {
                var m = section.Get<MaxioOptions>() ?? new MaxioOptions();
                o.BasicAuth = new BasicAuthCredentials { Username = m.ApiKey!, Password = "x" };
                if (!string.IsNullOrWhiteSpace(m.BaseUrl))
                    o.Server.Production.Us.BaseUrl = m.BaseUrl!;
                else
                    o.Server.Production.Us.Site = m.Subdomain!;
                o.Timeout = TimeSpan.FromSeconds(10);                       // per attempt
                o.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
