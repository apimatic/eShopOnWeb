using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    // Default US server per maxio-spec/maxio/openapi.yaml (x-server-configuration).
    public Uri? GetBaseAddress()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) && Uri.CheckHostName(Subdomain) != UriHostNameType.Dns)
        {
            return null;
        }

        var address = string.IsNullOrWhiteSpace(BaseUrl) ? $"https://{Subdomain}.chargify.com" : BaseUrl;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            uri.Fragment.Length != 0 || uri.Query.Length != 0)
        {
            return null;
        }

        return uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp ? uri : null;
    }
}

internal static class MaxioBillingRegistration
{
    public static void AddMaxioBilling(this IServiceCollection services, MaxioOptions options)
    {
        services.AddSingleton(Options.Create(options));
        services.AddHttpClient<MaxioClient>(client =>
        {
            var baseAddress = options.GetBaseAddress();
            if (baseAddress is null || string.IsNullOrWhiteSpace(options.ApiKey) ||
                string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
            {
                throw new BillingException(503, "Subscription billing is unavailable.");
            }

            client.BaseAddress = baseAddress;
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x")));
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

        services.AddScoped<ISubscriptionBilling, SubscriptionBilling>();
        services.AddSingleton<SubscriptionSignupLocks>();
    }
}
