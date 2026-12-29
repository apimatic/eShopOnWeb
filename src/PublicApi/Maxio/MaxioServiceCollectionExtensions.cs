using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds and validates the Maxio: section (throws at startup when incomplete), then registers the
    /// SDK client (singleton, options captured once) and the subscription service.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>() ?? new MaxioOptions();
        settings.Validate();
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!,
                    Password = "x" // Maxio basic auth: the API key is the user name, the password is the constant "x"
                };
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt
                options.Retry = new RetryOptions { MaxRetries = 2 };

                if (settings.IsEu)
                {
                    options.Environment = ServerEnvironment.Eu;
                    options.Server.Production.Eu.Site = settings.Subdomain!;
                }
                else
                {
                    options.Environment = ServerEnvironment.Us;
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Used verbatim as the API base address.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<SubscriptionService>();
        return services;
    }
}
