using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSettings
{
    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }
}

public static class SubscriptionRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddScoped<SubscriptionHandler>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<MaxioBilling>();
        services.AddScoped<BillingWrites>();
        services.AddHostedService<BillingRecovery>();

        services.AddOptions<MaxioSettings>().BindConfiguration("Maxio")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required")
            .Validate(s => !string.IsNullOrWhiteSpace(s.BaseUrl) ||
                Uri.CheckHostName(s.Subdomain) == UriHostNameType.Dns && !s.Subdomain.Contains('.'),
                "Maxio:Subdomain must be a site name when Maxio:BaseUrl is absent")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) ||
                Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var uri) &&
                uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0,
                "Maxio:BaseUrl must be an absolute HTTP or HTTPS address")
            .ValidateOnStart();

        services.AddHttpClient(nameof(MaxioAdvancedBillingClient), c => c.Timeout = Timeout.InfiniteTimeSpan)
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
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Timeout = TimeSpan.FromSeconds(5),
                Retry = new RetryOptions { MaxRetries = 1 },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };
            var server = options.Server.Production.Us;
            if (string.IsNullOrWhiteSpace(settings.BaseUrl))
                server.Site = settings.Subdomain;
            else
                server.BaseUrl = settings.BaseUrl;

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(MaxioAdvancedBillingClient));
            return new MaxioAdvancedBillingClient(http, options);
        });
    }
}
