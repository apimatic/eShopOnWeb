using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionConfiguration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration,
        IHostEnvironment environment)
    {
        services.AddOptions<MaxioOptions>().Bind(configuration.GetSection("Maxio"))
            .PostConfigure(options =>
            {
                options.ApiKey ??= configuration["MAXIO_API_KEY"];
                options.Subdomain ??= configuration["MAXIO_SITE_SUBDOMAIN"];
                options.ProductFamilyHandle ??= configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"];
            });

        services.AddSingleton<MaxioRequestLimits>();
        services.AddHttpClient<MaxioClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
            client.BaseAddress = options.GetBaseAddress();
            client.Timeout = TimeSpan.FromSeconds(120);
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:X"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            MaxConnectionsPerServer = 4
        })
        .RemoveAllLoggers();

        services.AddScoped<ISubscriptionBilling>(provider => new MaxioBilling(
            provider.GetRequiredService<MaxioClient>(),
            provider.GetRequiredService<MaxioRequestLimits>(),
            provider.GetRequiredService<IOptions<MaxioOptions>>().Value.ProductFamilyHandle!,
            sandboxOnly: environment.IsDevelopment()));
    }
}
