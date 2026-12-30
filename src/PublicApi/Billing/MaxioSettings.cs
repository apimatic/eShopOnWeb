using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    internal bool Enabled => ApiKey is not null || Subdomain is not null || ProductFamilyHandle is not null || BaseUrl is not null;
}

internal sealed record MaxioConnection(MaxioSettings Settings, MaxioAdvancedBillingClient? Client);

internal static class SubscriptionBillingRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services)
    {
        services.AddOptions<MaxioSettings>()
            .BindConfiguration("Maxio")
            .Validate(settings => !settings.Enabled || !string.IsNullOrWhiteSpace(settings.ApiKey), "Maxio:ApiKey is required.")
            .Validate(settings => !settings.Enabled || !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle),
                "Maxio:ProductFamilyHandle is required.")
            .Validate(settings => !settings.Enabled || settings.BaseUrl is not null || IsSubdomain(settings.Subdomain),
                "Maxio:Subdomain must be a single DNS label when Maxio:BaseUrl is unset.")
            .Validate(settings => settings.BaseUrl is null || IsBaseUrl(settings.BaseUrl),
                "Maxio:BaseUrl must be an absolute HTTP or HTTPS API base address.")
            .ValidateOnStart();

        services.AddScoped<ISubscriptionBilling, SubscriptionBilling>();
        services.AddScoped<BillingWriteClaims>();
        const string clientName = nameof(MaxioAdvancedBillingClient);
        services.AddHttpClient(clientName, httpClient => httpClient.Timeout = Timeout.InfiniteTimeSpan)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(provider =>
        {
            var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
            if (!settings.Enabled)
            {
                return new MaxioConnection(settings, null);
            }

            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(6),
                Retry = new RetryOptions { MaxRetries = 1 },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };

            if (settings.BaseUrl is not null)
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
            }

            var httpClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);
            return new MaxioConnection(settings, new MaxioAdvancedBillingClient(httpClient, options));
        });
    }

    private static bool IsSubdomain(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Uri.CheckHostName(value) == UriHostNameType.Dns && !value.Contains('.');

    private static bool IsBaseUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
}
