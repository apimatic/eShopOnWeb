using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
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

    public static void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection("Maxio"))
            .PostConfigure(settings =>
            {
                settings.ApiKey ??= configuration["MAXIO_API_KEY"];
                settings.Subdomain ??= configuration["MAXIO_SITE_SUBDOMAIN"];
                settings.ProductFamilyHandle ??= configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"];
            })
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Missing Maxio:ApiKey")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Missing Maxio:ProductFamilyHandle")
            .Validate(s => s.BaseUrl != null || Regex.IsMatch(s.Subdomain ?? "", @"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,62}\z"),
                "Missing or invalid Maxio:Subdomain")
            .Validate(s => s.BaseUrl == null || (Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var url)
                && (url.Scheme == Uri.UriSchemeHttps || (url.IsLoopback && url.Scheme == Uri.UriSchemeHttp))
                && url.UserInfo == "" && url.Query == "" && url.Fragment == ""), "Invalid Maxio:BaseUrl")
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
            var client = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(MaxioAdvancedBillingClient));
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Logging = new() { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false },
                Retry = new() { MaxRetries = 1 },
                Timeout = TimeSpan.FromSeconds(6)
            };
            if (settings.BaseUrl != null)
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain!;
            return new MaxioAdvancedBillingClient(client, options);
        });
    }
}
