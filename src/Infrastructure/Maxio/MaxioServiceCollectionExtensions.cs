using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio-backed subscription service. Throws immediately (host refuses to start) when the
    /// <c>Maxio:</c> section is incomplete. Options are captured once: rotating the key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var options = new MaxioOptions();
        configuration.GetSection(MaxioOptions.SectionName).Bind(options);
        options.Validate();

        services.AddSingleton(Options.Create(options));

        services.AddMaxioAdvancedBillingClient(o =>
            {
                o.Environment = ServerEnvironment.Us;
                o.BasicAuth = new BasicAuthCredentials { Username = options.ApiKey!, Password = "x" };
                o.Server.Production.Us.Site = options.Subdomain!;
                if (!string.IsNullOrWhiteSpace(options.BaseUrl))
                    o.Server.Production.Us.BaseUrl = options.BaseUrl!;
                o.Timeout = TimeSpan.FromSeconds(options.AttemptTimeoutSeconds);
                // Request bodies carry customer names/emails: never log them.
                o.Logging = o.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StripedLocks>();
        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
