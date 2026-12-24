using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionServices
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>().Bind(configuration.GetSection("Maxio"))
            .PostConfigure(options =>
            {
                options.ApiKey ??= configuration["MAXIO_API_KEY"];
                options.Subdomain ??= configuration["MAXIO_SITE_SUBDOMAIN"];
                options.ProductFamilyHandle ??= configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"];
            });
        services.AddHttpClient<MaxioApi>()
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddScoped<EnrollmentLock>();
        services.AddScoped<ISubscriptionBilling, MaxioBilling>();
    }
}
