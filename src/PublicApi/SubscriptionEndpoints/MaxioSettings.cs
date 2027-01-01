using System;
using System.Net.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
        {
            throw ConfigurationError();
        }

        var address = BaseUrl;
        if (string.IsNullOrWhiteSpace(address))
        {
            if (string.IsNullOrWhiteSpace(Subdomain) ||
                !System.Text.RegularExpressions.Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
            {
                throw ConfigurationError();
            }

            address = $"https://{Subdomain}.chargify.com/";
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw ConfigurationError();
        }

        return uri;
    }

    private static BillingException ConfigurationError() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");
}

internal static class MaxioServiceRegistration
{
    public static void AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection("Maxio"));
        services.AddScoped<SubscriptionService>();
        services.AddHttpClient<MaxioClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .RemoveAllLoggers();
    }
}
