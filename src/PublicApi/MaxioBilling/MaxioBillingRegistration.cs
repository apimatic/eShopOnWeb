using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public static class MaxioBillingRegistration
{
    public const string HttpClientName = "MaxioAdvancedBilling";

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);
        var options = section.Get<MaxioOptions>() ?? new MaxioOptions();
        MaxioOptions.Validate(options);

        services.Configure<MaxioOptions>(section);

        services.AddHttpClient(HttpClientName, httpClient =>
            {
                httpClient.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(serviceProvider =>
        {
            var httpClient = serviceProvider
                .GetRequiredService<IHttpClientFactory>()
                .CreateClient(HttpClientName);

            var clientOptions = new MaxioAdvancedBillingClientOptions
            {
                Environment = options.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials
                {
                    Username = options.ApiKey,
                    Password = "x"
                },
                Timeout = TimeSpan.FromSeconds(10),
                Logging = new LoggingOptions
                {
                    LoggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false
                }
            };

            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                if (options.IsEu)
                {
                    clientOptions.Server.Production.Eu.BaseUrl = options.BaseUrl!;
                }
                else
                {
                    clientOptions.Server.Production.Us.BaseUrl = options.BaseUrl!;
                }
            }
            else if (options.IsEu)
            {
                clientOptions.Server.Production.Eu.Site = options.Subdomain;
            }
            else
            {
                clientOptions.Server.Production.Us.Site = options.Subdomain;
            }

            return new MaxioAdvancedBillingClient(httpClient, clientOptions);
        });

        services.AddScoped<MaxioBillingService>();

        return services;
    }
}
