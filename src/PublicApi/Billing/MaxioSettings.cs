using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri? GetBaseAddress()
    {
        var address = BaseUrl;
        if (string.IsNullOrEmpty(address))
        {
            if (string.IsNullOrWhiteSpace(Subdomain) || Subdomain.Contains('.') ||
                Uri.CheckHostName(Subdomain) != UriHostNameType.Dns)
            {
                return null;
            }

            address = $"https://{Subdomain}.chargify.com/";
        }

        return Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            (uri.Scheme is "https" or "http") && uri.UserInfo.Length == 0 &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;
    }
}

internal static class MaxioBillingRegistration
{
    public static void AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection("Maxio"));
        services.AddHttpClient<MaxioClient>((provider, client) =>
            {
                client.BaseAddress = provider.GetRequiredService<IOptions<MaxioSettings>>().Value.GetBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(15);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .RemoveAllLoggers();
        services.AddScoped<SubscriptionBilling>();
    }
}
