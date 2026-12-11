using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio subscription billing from the "Maxio" configuration section.
    /// The host refuses to start when ApiKey, ProductFamilyHandle or (Subdomain/BaseUrl) is missing.
    /// The client is built once, on first resolve: a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);
        services.AddOptions<MaxioOptions>()
            .Bind(section)
            .Validate(MaxioOptions.IsValid,
                "Maxio configuration is incomplete: set Maxio:ApiKey, Maxio:ProductFamilyHandle and Maxio:Subdomain (or Maxio:BaseUrl).")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            // Read when the client is first resolved.
            var o = section.Get<MaxioOptions>() ?? new MaxioOptions();
            options.BasicAuth = new BasicAuthCredentials { Username = o.ApiKey, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(o.AttemptTimeoutSeconds);
            if (!string.IsNullOrWhiteSpace(o.BaseUrl))
                options.Server.Production.Us.BaseUrl = o.BaseUrl!;
            else
                options.Server.Production.Us.Site = o.Subdomain!;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<Converge>();
        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
