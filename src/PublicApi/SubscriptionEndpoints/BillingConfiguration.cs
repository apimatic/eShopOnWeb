using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
    public bool Enabled => ApiKey is not null || Subdomain is not null || ProductFamilyHandle is not null || BaseUrl is not null;

    public static bool IsHandle(string? value) => value is { Length: > 0 and <= 255 } &&
        Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9_-]*\z");
    public static bool IsSite(string? value) => value is { Length: > 0 and <= 63 } &&
        Regex.IsMatch(value, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\z");
    public bool ValidTarget() => BaseUrl is null ? IsSite(Subdomain) :
        !BaseUrl.Contains('{') && !BaseUrl.Contains('}') && BaseUrl.Trim() == BaseUrl &&
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || (uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
}

internal static class BillingConfiguration
{
    internal const string HttpClientName = "MaxioBilling";

    internal static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration config, bool development)
    {
        services.AddOptions<MaxioSettings>().Bind(config.GetSection("Maxio"))
            .Validate(s => !s.Enabled || !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => !s.Enabled || MaxioSettings.IsHandle(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is invalid or missing.")
            .Validate(s => !s.Enabled || s.ValidTarget(), "Configure Maxio:Subdomain or a valid HTTPS (or loopback HTTP) Maxio:BaseUrl.")
            .Validate(s => !s.Enabled || development || BillingConfiguration.HasDeploymentSigningKey(config),
                "Billing requires a private Jwt:SigningKey outside Development.")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .AddHttpMessageHandler(() => new SingleBillingSendHandler())
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AllowAutoRedirect = false,
                UseCookies = false
            });
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey ?? "", Password = "x" },
                Environment = ServerEnvironment.Us,
                Timeout = TimeSpan.FromSeconds(3),
                Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(200) },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };
            if (settings.BaseUrl is not null)
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else if (settings.Subdomain is not null)
                options.Server.Production.Us.Site = settings.Subdomain;
            return new MaxioAdvancedBillingClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), options);
        });
        services.AddSingleton(new BillingRuntime(development));
        services.AddScoped<MaxioGateway>();
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<SubscriptionBilling>();
        services.AddHostedService<BillingReconciler>();
    }

    internal static bool HasDeploymentSigningKey(IConfiguration config) =>
        config["Jwt:SigningKey"] is { Length: >= 32 } value && !string.IsNullOrWhiteSpace(value) &&
        value != Microsoft.eShopWeb.ApplicationCore.Constants.AuthorizationConstants.JWT_SECRET_KEY;
}

internal sealed record BillingRuntime(bool SandboxOnly);
