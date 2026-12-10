using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        // Fail fast: the host refuses to start without credentials.
        settings.Validate();
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            // The username is the API key, the password is the constant "x".
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(8); // per attempt; the whole call is bounded by MaxioFacade

            var useEu = string.Equals(settings.Environment, "eu", StringComparison.OrdinalIgnoreCase);
            options.Environment = useEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Maxio:BaseUrl is used verbatim as the API base address.
                if (useEu) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                else options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            else if (useEu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain!;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<MaxioFacade>();
        services.AddScoped<SubscribablePlans>();
        services.AddScoped<WriteClaims>();
        return services;
    }
}
