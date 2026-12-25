using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
    public bool Enabled => ApiKey != null || Subdomain != null || ProductFamilyHandle != null || BaseUrl != null;

    internal const string HttpClientName = "MaxioBilling";

    public static void Register(IServiceCollection services, IConfiguration configuration, bool development)
    {
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection("Maxio"))
            .Validate(s => !s.Enabled || !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => !s.Enabled || !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(s => !s.Enabled || s.BaseUrl != null ||
                Regex.IsMatch(s.Subdomain ?? "", @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"),
                "Maxio:Subdomain must be a valid site label when Maxio:BaseUrl is not set.")
            .Validate(s => s.BaseUrl == null || IsSafeBaseUrl(s.BaseUrl),
                "Maxio:BaseUrl must be an absolute HTTPS URL (HTTP allowed only for loopback), without credentials, query or fragment.")
            .Validate(s => !s.Enabled || development || !string.IsNullOrWhiteSpace(configuration["Authentication:JwtSigningKey"]),
                "Authentication:JwtSigningKey is required for billing outside Development.")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, http => http.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AllowAutoRedirect = false,
                UseCookies = false
            });
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            if (!settings.Enabled) throw BillingException.Unavailable("Subscription billing is not configured.");

            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Retry = RetryOptions.Disabled(),
                Timeout = TimeSpan.FromSeconds(5),
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };
            if (settings.BaseUrl is not null)
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain!;
            return new MaxioAdvancedBillingClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), options);
        });
        services.AddScoped<MaxioBillingGateway>();
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<SubscriptionSignupService>();
    }

    private static bool IsSafeBaseUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && url == url.Trim() &&
        (uri.Scheme == Uri.UriSchemeHttps || (uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
}
