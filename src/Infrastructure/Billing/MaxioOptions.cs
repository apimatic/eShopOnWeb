using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri? GetBaseAddress()
    {
        if (BaseUrl is null && (string.IsNullOrWhiteSpace(Subdomain) ||
            Uri.CheckHostName(Subdomain) != UriHostNameType.Dns || Subdomain.Contains('.')))
        {
            return null;
        }

        var address = BaseUrl ?? $"https://{Subdomain}.chargify.com/";
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri
            : null;
    }
}

public static class MaxioBillingRegistration
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection("Maxio"))
            .PostConfigure(options =>
            {
                options.ApiKey ??= configuration["MAXIO_API_KEY"];
                options.Subdomain ??= configuration["MAXIO_SITE_SUBDOMAIN"];
                options.ProductFamilyHandle ??= configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"];
            });

        services.AddHttpClient<MaxioClient>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                MaxConnectionsPerServer = 4
            })
            .RedactLoggedHeaders(header => header.Equals("Authorization", StringComparison.OrdinalIgnoreCase));
        services.AddScoped(provider => new MaxioSubscriptionBilling(provider.GetRequiredService<MaxioClient>(),
            provider.GetRequiredService<IOptions<MaxioOptions>>().Value.ProductFamilyHandle));
        return services;
    }
}
