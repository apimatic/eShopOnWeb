using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioOptions
{
    public const string Section = "Maxio";
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(ProductFamilyHandle)
        && ResolveBaseAddress() is not null;

    public Uri? ResolveBaseAddress()
    {
        if (BaseUrl is not null and not "")
        {
            return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
                && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
                    ? uri : null;
        }

        // A single DNS label, not a URL or a host supplied by the caller.
        if (string.IsNullOrWhiteSpace(Subdomain) || Subdomain.Length > 63
            || !char.IsAsciiLetterOrDigit(Subdomain[0]) || !char.IsAsciiLetterOrDigit(Subdomain[^1]))
            return null;
        foreach (var c in Subdomain)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '-') return null;
        }
        return new Uri($"https://{Subdomain}.chargify.com/");
    }
}

internal static class MaxioRegistration
{
    public static void AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.Section));
        services.AddHttpClient<MaxioClient>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                client.BaseAddress = options.ResolveBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(15);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                if (options.IsConfigured)
                {
                    var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:X"));
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers(); // Log status and operation only, never headers or customer references in URLs.
        services.AddScoped<SubscriptionBilling>();
    }
}
