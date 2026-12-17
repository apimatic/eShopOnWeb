using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptionBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Configure<IConfiguration>((options, config) =>
            {
                if (string.IsNullOrWhiteSpace(options.ApiKey))
                {
                    options.ApiKey = config["MAXIO_API_KEY"] ?? string.Empty;
                }

                if (string.IsNullOrWhiteSpace(options.Subdomain))
                {
                    options.Subdomain = config["MAXIO_SITE_SUBDOMAIN"] ?? string.Empty;
                }

                if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
                {
                    options.ProductFamilyHandle = config["MAXIO_DEFAULT_PRODUCT_FAMILY"] ?? string.Empty;
                }

                if (string.IsNullOrWhiteSpace(options.BaseUrl))
                {
                    options.BaseUrl = config["MAXIO_BASE_URL"] ?? string.Empty;
                }

                var environment = config["MAXIO_ENVIRONMENT"];
                if (!string.IsNullOrWhiteSpace(environment))
                {
                    options.Environment = environment!;
                }
            });

        services.AddHttpClient<IMaxioClient, MaxioClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();

        return services;
    }
}
