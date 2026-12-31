using System;
using System.ComponentModel.DataAnnotations;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSettings
{
    [Required]
    public string ApiKey { get; set; } = "";

    [Required, RegularExpression(@"[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?")]
    public string Subdomain { get; set; } = "";

    [Required]
    public string ProductFamilyHandle { get; set; } = "";

    public string? BaseUrl { get; set; }
}

internal static class BillingConfiguration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<MaxioBilling>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<BillingRequest>();
        services.AddOptions<MaxioSettings>()
            .Configure(settings =>
            {
                // Explicit section values (including user secrets) take precedence over environment defaults.
                settings.ApiKey = configuration["MAXIO_API_KEY"] ?? "";
                settings.Subdomain = configuration["MAXIO_SITE_SUBDOMAIN"] ?? "";
                settings.ProductFamilyHandle = configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"] ?? "";
            })
            .Bind(configuration.GetSection("Maxio"))
            .ValidateDataAnnotations()
            .Validate(s => string.IsNullOrEmpty(s.BaseUrl) ||
                (Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var uri) &&
                 (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) &&
                 uri.UserInfo == "" && uri.Query == "" && uri.Fragment == ""),
                "Maxio:BaseUrl must be an HTTPS base address or a loopback HTTP address.")
            .ValidateOnStart();

        services.AddHttpClient(nameof(MaxioAdvancedBillingClient), c => c.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Logging = new() { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false },
                Timeout = TimeSpan.FromSeconds(10),
                Retry = new() { MaxRetries = 1 }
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
