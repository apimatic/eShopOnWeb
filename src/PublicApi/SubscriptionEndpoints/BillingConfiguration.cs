using System;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
    public bool RequireSandbox { get; set; }
    public string SiteKey => BillingConfiguration.Digest(Subdomain.ToLowerInvariant());
}

internal static class BillingConfiguration
{
    public static bool IsEnabled(IConfiguration configuration) => configuration.GetSection("Maxio").Exists();

    private static MaxioSettings ReadSettings(IConfiguration configuration, bool requireSandbox)
    {
        var section = configuration.GetSection("Maxio");
        var settings = new MaxioSettings
        {
            ApiKey = section["ApiKey"] ?? "",
            Subdomain = section["Subdomain"] ?? "",
            ProductFamilyHandle = section["ProductFamilyHandle"] ?? "",
            BaseUrl = section["BaseUrl"],
            RequireSandbox = requireSandbox
        };
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) throw Invalid("ApiKey");
        if (!Regex.IsMatch(settings.Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z")) throw Invalid("Subdomain");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle) || settings.ProductFamilyHandle.Length > 255)
            throw Invalid("ProductFamilyHandle");
        if (settings.BaseUrl is { } url &&
            (url != url.Trim() || url.Contains('{') || url.Contains('}') || !Uri.TryCreate(url, UriKind.Absolute, out var address) ||
             address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0 ||
             (address.Scheme != Uri.UriSchemeHttps && !(requireSandbox && address.IsLoopback && address.Scheme == Uri.UriSchemeHttp))))
            throw Invalid("BaseUrl");
        return settings;
    }

    public static void AddSubscriptionBilling(this IServiceCollection services, bool requireSandbox)
    {
        services.AddSingleton(sp => ReadSettings(sp.GetRequiredService<IConfiguration>(), requireSandbox));
        const string transportName = MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName;
        services.AddHttpClient(transportName, http => http.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false
        })
        .RemoveAllLoggers();

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<MaxioSettings>();
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Environment = ServerEnvironment.Us,
                Timeout = TimeSpan.FromSeconds(4),
                Retry = RetryOptions.Disabled(),
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };
            options.Server.Production.Us.Site = settings.Subdomain;
            if (settings.BaseUrl is not null) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            return new MaxioAdvancedBillingClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(transportName), options);
        });
        services.AddScoped<MaxioGateway>();
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<SubscriptionBilling>();
        services.AddHostedService<BillingReconciler>();
    }

    public static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static InvalidOperationException Invalid(string name) => new($"Maxio:{name} is missing or invalid.");
}
