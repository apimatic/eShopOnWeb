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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSettings
{
    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }

    internal static void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<SubscriptionService>();
        services.AddScoped<BillingWrites>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection("Maxio"))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(o => !string.IsNullOrEmpty(o.BaseUrl) || Regex.IsMatch(o.Subdomain, @"\A[a-zA-Z0-9-]{1,63}\z"),
                "Maxio:Subdomain must be a site label when Maxio:BaseUrl is absent.")
            .Validate(o => string.IsNullOrEmpty(o.BaseUrl) ||
                (Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
                uri.UserInfo == "" && uri.Query == "" && uri.Fragment == ""),
                "Maxio:BaseUrl must be an absolute HTTP(S) base address.")
            .ValidateOnStart();

        services.AddHttpClient(nameof(MaxioAdvancedBillingClient), client => client.Timeout = Timeout.InfiniteTimeSpan)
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
                Timeout = TimeSpan.FromSeconds(6),
                Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(250) },
                Logging = new LoggingOptions
                {
                    // SDK URLs contain tenant, plan and customer identifiers.
                    LoggerFactory = NullLoggerFactory.Instance,
                    LogRequestBody = false
                }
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
