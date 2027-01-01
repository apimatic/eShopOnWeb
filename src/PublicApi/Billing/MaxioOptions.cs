using System;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

internal static class MaxioServiceCollectionExtensions
{
    public static void AddMaxioBilling(this IServiceCollection services)
    {
        services.AddOptions<MaxioOptions>().BindConfiguration("Maxio").PostConfigure(options =>
        {
            options.ApiKey ??= Environment.GetEnvironmentVariable("MAXIO_API_KEY");
            options.Subdomain ??= Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN");
            options.ProductFamilyHandle ??= Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY");
        });

        services.AddHttpClient<MaxioClient>((provider, client) =>
            MaxioClient.Configure(client, provider.GetRequiredService<IOptions<MaxioOptions>>().Value))
            .RedactLoggedHeaders(new[] { "Authorization" })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                MaxConnectionsPerServer = 4,
                UseCookies = false
            });
        services.AddScoped(provider => new SubscriptionBillingService(provider.GetRequiredService<MaxioClient>()));
    }
}
