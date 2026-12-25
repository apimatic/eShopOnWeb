using System;
using System.Net.Http;
using System.Text.RegularExpressions;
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
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

internal static class MaxioConfiguration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection("Maxio"))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => Regex.IsMatch(s.Subdomain, "^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\\z"),
                "Maxio:Subdomain must be a valid DNS label.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle) && s.ProductFamilyHandle == s.ProductFamilyHandle.Trim(),
                "Maxio:ProductFamilyHandle is required and must not have surrounding whitespace.")
            .Validate(s => ValidOverride(s.BaseUrl), "Maxio:BaseUrl must be an absolute HTTPS URL without credentials, query or fragment.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient()
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        // Build once from validated configuration, using the SDK's named transport.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Timeout = TimeSpan.FromSeconds(4),
                Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(250) },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };
            options.Server.Production.Us.Site = settings.Subdomain;
            if (settings.BaseUrl is not null)
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddScoped<BillingClaims>();
        services.AddScoped<MaxioGateway>();
        services.AddScoped<SubscriptionBilling>();
        services.AddHostedService<BillingReconciliationWorker>();
    }

    private static bool ValidOverride(string? value) => value is null ||
        (Uri.TryCreate(value, UriKind.Absolute, out var url) &&
            (url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)) &&
            url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0);
}
