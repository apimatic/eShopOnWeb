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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    public bool HasValidServer() => string.IsNullOrEmpty(BaseUrl)
        ? Regex.IsMatch(Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z")
        : Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
          && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
          && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
}

public static class BillingRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<MaxioGateway>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<ApplicationCore.Interfaces.ISubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<IBillingReconciler>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection("Maxio"))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(s => s.HasValidServer(), "Set a valid Maxio:Subdomain or Maxio:BaseUrl.")
            .ValidateOnStart();

        services.AddHttpClient(nameof(MaxioAdvancedBillingClient), c => c.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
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
                Timeout = TimeSpan.FromSeconds(4),
                Retry = new RetryOptions { MaxRetries = 1 },
                Logging = new LoggingOptions
                {
                    LoggerFactory = NullLoggerFactory.Instance,
                    LogRequestBody = false,
                    RedactedKeys = [..new LoggingOptions().RedactedKeys, "email", "first_name", "last_name",
                        "reference", "customer_id", "customer_reference"]
                }
            };
            if (!string.IsNullOrEmpty(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain;

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(MaxioAdvancedBillingClient));
            return new MaxioAdvancedBillingClient(http, options);
        });
    }
}
