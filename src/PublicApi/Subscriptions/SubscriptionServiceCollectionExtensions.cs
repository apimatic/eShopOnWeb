using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionServiceCollectionExtensions
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.BaseUrl) || !string.IsNullOrWhiteSpace(settings.Subdomain), "Maxio:Subdomain is not configured.")
            .Validate(settings => string.IsNullOrWhiteSpace(settings.BaseUrl) || Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _), "Maxio:BaseUrl must be an absolute URI.")
            .ValidateOnStart();

        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                };
                options.Environment = ServerEnvironment.Us;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain;
                }

                options.Timeout = TimeSpan.FromSeconds(10);
                options.Logging = new LoggingOptions
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }
}
