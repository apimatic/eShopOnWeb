using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSettings
{
    public string? ApiKey { get; init; }
    public string? Subdomain { get; init; }
    public string? ProductFamilyHandle { get; init; }
    public string? BaseUrl { get; init; }

    internal bool Enabled => ApiKey is not null;
    internal bool IsConfigured => ApiKey is not null || Subdomain is not null ||
                                  ProductFamilyHandle is not null || BaseUrl is not null;
    internal string BillingTarget => BaseUrl?.TrimEnd('/') ?? Subdomain!.ToLowerInvariant();
}

internal static class SubscriptionBillingRegistration
{
    internal static void AddSubscriptionBilling(this IServiceCollection services)
    {
        services.AddOptions<MaxioSettings>()
            .BindConfiguration("Maxio")
            .Validate(settings => !settings.IsConfigured ||
                (!string.IsNullOrWhiteSpace(settings.ApiKey) && !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle)),
                "Maxio:ApiKey and Maxio:ProductFamilyHandle must be configured.")
            .Validate(settings => !settings.IsConfigured || HasValidAddress(settings),
                "Configure Maxio:Subdomain as a site name or Maxio:BaseUrl as an absolute HTTP or HTTPS base address.")
            .ValidateOnStart();

        services.AddSingleton(sp => sp.GetRequiredService<IOptions<MaxioSettings>>().Value);
        services.AddScoped<SubscriptionBilling>();

        const string clientName = MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName;
        services.AddHttpClient(clientName, http => http.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .SetHandlerLifetime(System.Threading.Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<MaxioSettings>();
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                Timeout = TimeSpan.FromSeconds(5),
                Retry = new RetryOptions { MaxRetries = 1 },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
            };

            if (settings.Enabled)
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            if (settings.BaseUrl is { } baseUrl)
                options.Server.Production.Us.BaseUrl = baseUrl;
            else if (settings.Subdomain is { } subdomain)
                options.Server.Production.Us.Site = subdomain;

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);
            return new MaxioAdvancedBillingClient(http, options);
        });
    }

    private static bool HasValidAddress(MaxioSettings settings)
    {
        if (settings.BaseUrl is { } baseUrl)
        {
            return Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
                   uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 &&
                   uri.Query.Length == 0 && uri.Fragment.Length == 0;
        }

        return settings.Subdomain is { } subdomain &&
               Regex.IsMatch(subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z");
    }
}
