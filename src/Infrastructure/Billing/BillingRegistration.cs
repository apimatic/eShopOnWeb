using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Billing;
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
}

public static class BillingRegistration
{
    public const string ClientName = "SubscriptionBilling";

    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration, bool sandboxOnly)
    {
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection("Maxio"))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(s => s.BaseUrl != null || Regex.IsMatch(s.Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"),
                "Maxio:Subdomain must be a DNS label when deriving the URL.")
            .Validate(s => s.BaseUrl == null || (Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var url) &&
                (url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)) &&
                url.UserInfo == "" && url.Query == "" && url.Fragment == ""), "Invalid Maxio:BaseUrl.")
            .ValidateOnStart();

        services.AddHttpClient(ClientName, http => http.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<MaxioSettings>>().Value);
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<MaxioSettings>();
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Timeout = TimeSpan.FromSeconds(5),
                Retry = new RetryOptions { MaxRetries = 1 }
            };
            options.Logging = options.Logging with
            {
                LoggerFactory = NullLoggerFactory.Instance,
                LogRequestBody = false,
                RedactedKeys = [.. options.Logging.RedactedKeys, "first_name", "last_name", "email", "reference", "customer_id"]
            };
            if (settings.BaseUrl != null)
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain;

            return new MaxioAdvancedBillingClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName), options);
        });
        services.AddScoped<MaxioAccounts>();
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<BillingWrites>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<ISubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<IBillingRecovery, BillingRecovery>();
        services.AddScoped(sp => new PlanCatalog(sp.GetRequiredService<MaxioAdvancedBillingClient>(),
            sp.GetRequiredService<MaxioSettings>(), sandboxOnly));
    }
}
