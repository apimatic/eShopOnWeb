using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri? GetBaseAddress()
    {
        // openapi.yaml: https://{site}.chargify.com
        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (string.IsNullOrWhiteSpace(Subdomain) ||
                !System.Text.RegularExpressions.Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
            {
                return null;
            }

            address = $"https://{Subdomain}.chargify.com";
        }

        return Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;
    }
}

internal static class SubscriptionBillingRegistration
{
    internal static void AddSubscriptionBilling(this IServiceCollection services, IConfigurationSection section)
    {
        services.AddOptions<MaxioOptions>().Bind(section);
        services.AddScoped<SubscriptionBilling>();
        services.AddHttpClient<MaxioClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .RemoveAllLoggers();
    }
}
