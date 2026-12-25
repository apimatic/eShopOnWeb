using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
    public bool SandboxOnly { get; private set; }
    public void SetSandboxOnly(bool value) => SandboxOnly = value;
}

public static class BillingRegistration
{
    public static void AddBilling(this IServiceCollection services, IConfiguration configuration, bool sandboxOnly)
    {
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>() ?? new();
        settings.SetSandboxOnly(sandboxOnly);
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain)) throw new InvalidOperationException("Maxio:Subdomain is required.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle)) throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http")))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) URL.");
        services.AddSingleton(settings);
        services.AddHttpClient("maxio", c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
        services.AddSingleton(sp =>
        {
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Timeout = TimeSpan.FromSeconds(10),
                Retry = RetryOptions.Disabled(),
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), LogRequestBody = false,
                    RedactedKeys = new[] { "sig", "signature", "access_token", "apikey", "api_key", "client_secret", "password", "refresh_token", "code", "assertion", "client_assertion", "first_name", "last_name", "email", "reference" } }
            };
            options.Server.Production.Us.Site = settings.Subdomain;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            return new MaxioAdvancedBillingClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("maxio"), options);
        });
        services.AddScoped<BillingService>();
        services.AddHostedService<BillingReconciler>();
    }
}
