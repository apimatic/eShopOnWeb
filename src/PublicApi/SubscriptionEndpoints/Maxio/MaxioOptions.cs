using System;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal Uri GetBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var address) &&
                (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)) &&
                address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0)
            {
                return address;
            }
            throw InvalidConfiguration();
        }

        if (string.IsNullOrWhiteSpace(Subdomain) || Subdomain.Contains('.') ||
            Uri.CheckHostName(Subdomain) != UriHostNameType.Dns)
        {
            throw InvalidConfiguration();
        }

        return new Uri($"https://{Subdomain}.chargify.com/");
    }

    internal static BillingException InvalidConfiguration() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is not configured correctly.");
}

internal static class MaxioRegistration
{
    internal static void AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection("Maxio"));
        services.AddHttpClient<MaxioClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false })
        .RemoveAllLoggers();
        services.AddScoped(provider => new SubscriptionBilling(provider.GetRequiredService<MaxioClient>()));
        services.AddScoped<BillingErrorFilter>();
    }
}
