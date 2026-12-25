using System;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public Uri? GetBaseAddress(bool development)
    {
        if (string.IsNullOrWhiteSpace(ApiKey) || string.IsNullOrWhiteSpace(ProductFamilyHandle))
            return null;

        var address = BaseUrl;
        if (string.IsNullOrEmpty(address))
        {
            if (Subdomain == null || !Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
                return null;
            address = $"https://{Subdomain}.chargify.com";
        }

        return Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || (development && uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) &&
            uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri : null;
    }
}

internal static class SubscriptionRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration, bool development)
    {
        var options = configuration.GetSection("Maxio").Get<MaxioOptions>() ?? new MaxioOptions();
        var baseAddress = options.GetBaseAddress(development);
        if (!string.IsNullOrWhiteSpace(options.ApiKey) && baseAddress == null)
            throw new InvalidOperationException("Maxio requires a product family and a valid subdomain or API base URL.");

        services.AddSingleton(options);
        services.AddHttpClient<MaxioClient>(http =>
            {
                http.BaseAddress = baseAddress;
                http.Timeout = TimeSpan.FromSeconds(15);
                http.MaxResponseContentBufferSize = 8 * 1024 * 1024;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(new[] { "Authorization" });
        services.AddScoped(sp => new SubscriptionBilling(
            sp.GetRequiredService<MaxioClient>(), options.ProductFamilyHandle, development));
    }
}
