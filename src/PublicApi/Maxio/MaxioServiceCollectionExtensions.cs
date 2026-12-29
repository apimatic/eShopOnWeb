using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        // Fail fast: the host refuses to start when a required Maxio setting is missing or blank.
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.CONFIG_NAME))
            .ValidateDataAnnotations()
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey) && !string.IsNullOrWhiteSpace(o.Subdomain) && !string.IsNullOrWhiteSpace(o.ProductFamilyHandle),
                "Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle must all be configured.")
            .ValidateOnStart();

        // Options are built once, when the singleton client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            // Resolved lazily; read straight from configuration so the callback needs no scoped services.
            var maxio = configuration.GetSection(MaxioOptions.CONFIG_NAME).Get<MaxioOptions>() ?? new MaxioOptions();
            options.Environment = ServerEnvironment.Us;
            options.BasicAuth = new BasicAuthCredentials { Username = maxio.ApiKey, Password = "x" };
            options.Server.Production.Us.Site = maxio.Subdomain;
            if (!string.IsNullOrWhiteSpace(maxio.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = maxio.BaseUrl;   // verbatim override
            }
            options.Timeout = TimeSpan.FromSeconds(10);                 // per attempt
            // LogRequestBody stays at its default (off): requests carry personal data. The DI extension supplies the LoggerFactory explicitly.
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
