using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

internal sealed record BillingMode(bool IsEnabled, bool RequireTestSite);

internal static class BillingConfiguration
{
    public static bool AddSubscriptionBilling(this IServiceCollection services, IConfiguration config, IHostEnvironment env)
    {
        var section = config.GetSection("Maxio");
        // An intentionally unconfigured one-time-commerce deployment need not have a billing account.
        var enabled = section.Exists();
        var testing = env.IsDevelopment() || env.IsEnvironment("Testing");
        services.AddSingleton(new BillingMode(enabled, testing));
        if (!enabled) return false;

        services.AddOptions<MaxioSettings>().Bind(section)
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => s.Subdomain is not null && Regex.IsMatch(s.Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"),
                "Maxio:Subdomain must be a DNS label.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(s => s.BaseUrl is null || IsSafeBaseUrl(s.BaseUrl, testing),
                "Maxio:BaseUrl must be an absolute HTTPS URL (or a development loopback HTTP URL) without credentials, a query, a fragment, or template placeholders.")
            .ValidateOnStart();

        services.AddHttpClient("MaxioBilling", http => http.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Timeout = TimeSpan.FromSeconds(10),
                Retry = RetryOptions.Disabled(),
                Logging = new LoggingOptions
                {
                    LoggerFactory = NullLoggerFactory.Instance,
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                }
            };
            options.Server.Production.Us.Site = settings.Subdomain;
            if (settings.BaseUrl is not null) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            return new MaxioAdvancedBillingClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("MaxioBilling"), options);
        });
        services.AddScoped<MaxioBillingGateway>();
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<SubscriptionBilling>();
        services.AddHostedService<BillingReconciliationWorker>();
        return true;
    }

    private static bool IsSafeBaseUrl(string value, bool testing) =>
        value == value.Trim() && !value.Contains('{') && !value.Contains('}') &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) &&
        string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment) &&
        (uri.Scheme == Uri.UriSchemeHttps || (testing && uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));
}
