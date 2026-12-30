using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSettings
{
    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }

    public static void Register(IServiceCollection services)
    {
        services.AddScoped<SubscriptionService>();
        services.AddScoped<BillingWrites>();
        services.AddOptions<MaxioSettings>()
            .BindConfiguration("Maxio")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(s => string.IsNullOrEmpty(s.BaseUrl)
                ? Uri.CheckHostName(s.Subdomain) == UriHostNameType.Dns && !s.Subdomain.Contains('.')
                : Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var url)
                    && url.Scheme is "https" or "http" && url.UserInfo == "" && url.Query == "" && url.Fragment == "",
                "Set Maxio:Subdomain or a valid Maxio:BaseUrl.")
            .ValidateOnStart();

        services.AddHttpClient(nameof(MaxioAdvancedBillingClient), c => c.Timeout = Timeout.InfiniteTimeSpan)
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
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Environment = ServerEnvironment.Us,
                Timeout = TimeSpan.FromSeconds(6),
                Retry = new() { MaxRetries = 1 },
                Logging = new() { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };
            if (string.IsNullOrEmpty(settings.BaseUrl))
                options.Server.Production.Us.Site = settings.Subdomain;
            else
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(MaxioAdvancedBillingClient));
            return new MaxioAdvancedBillingClient(http, options);
        });
    }
}
