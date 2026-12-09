using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client from the "Maxio" configuration section. The host refuses to start when a setting
    /// is missing or invalid. The options are built once, when the client is first resolved (a rotated key needs a restart).
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();
        if (!MaxioSettings.Validate(settings))
        {
            throw new InvalidOperationException(
                "Maxio is not configured: set Maxio:ApiKey, Maxio:Subdomain and Maxio:Environment (US or EU); " +
                "Maxio:BaseUrl, when set, must be an absolute http(s) URL.");
        }

        var eu = string.Equals(settings.Environment, "EU", StringComparison.OrdinalIgnoreCase);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                options.Timeout = TimeSpan.FromSeconds(25);
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Used verbatim as the API's base address.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                }
                else if (eu)
                {
                    options.Server.Production.Eu.Site = settings.Subdomain!;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
