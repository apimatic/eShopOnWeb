using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public bool IsConfigured => ApiKey is not null || Subdomain is not null ||
        ProductFamilyHandle is not null || BaseUrl is not null;

    public string SiteKey => string.IsNullOrEmpty(BaseUrl)
        ? Subdomain!.ToLowerInvariant()
        : BaseUrl.TrimEnd('/');
}

internal static class SubscriptionBillingConfiguration
{
    private const string HttpClientName = "MaxioBilling";

    public static void AddSubscriptionBilling(this IServiceCollection services, ConfigurationManager configuration,
        bool isProduction)
    {
        var fallback = new Dictionary<string, string?>();
        AddEnvironmentFallback(configuration, fallback, "Maxio:ApiKey", "MAXIO_API_KEY");
        AddEnvironmentFallback(configuration, fallback, "Maxio:Subdomain", "MAXIO_SITE_SUBDOMAIN");
        AddEnvironmentFallback(configuration, fallback, "Maxio:ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY");
        configuration.AddInMemoryCollection(fallback);

        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection("Maxio"))
            .Validate(settings => !settings.IsConfigured || !string.IsNullOrWhiteSpace(settings.ApiKey),
                "Maxio:ApiKey is required when subscription billing is configured.")
            .Validate(settings => !settings.IsConfigured || !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle),
                "Maxio:ProductFamilyHandle is required when subscription billing is configured.")
            .Validate(settings => !settings.IsConfigured || HasValidAddress(settings),
                "Configure a valid Maxio:Subdomain or an absolute HTTP(S) Maxio:BaseUrl.")
            .Validate(settings => !settings.IsConfigured || !isProduction ||
                configuration.GetValue<bool>("UseOnlyInMemoryDatabase") ||
                !string.IsNullOrWhiteSpace(configuration[JwtSigningKey.ConfigurationKey]),
                "Authorization:JwtSigningKey is required for SQL-backed subscription billing in production.")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .RemoveAllLoggers();

        services.AddSingleton(provider =>
        {
            var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Timeout = TimeSpan.FromSeconds(4),
                Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(250) },
                Logging = new LoggingOptions
                {
                    LoggerFactory = NullLoggerFactory.Instance,
                    LogRequestBody = false
                }
            };

            if (settings.IsConfigured)
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                if (string.IsNullOrEmpty(settings.BaseUrl))
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }
                else
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
            }

            var httpClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddScoped<SubscriptionBilling>();
    }

    private static bool HasValidAddress(MaxioSettings settings)
    {
        if (!string.IsNullOrEmpty(settings.BaseUrl))
        {
            return Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var address) &&
                address.Scheme is "http" or "https" && string.IsNullOrEmpty(address.UserInfo) &&
                string.IsNullOrEmpty(address.Query) && string.IsNullOrEmpty(address.Fragment);
        }

        return settings.Subdomain is { } subdomain &&
            Regex.IsMatch(subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z");
    }

    private static void AddEnvironmentFallback(ConfigurationManager configuration,
        IDictionary<string, string?> fallback, string key, string environmentVariable)
    {
        if (configuration[key] is null &&
            Environment.GetEnvironmentVariable(environmentVariable) is { Length: > 0 } value)
        {
            fallback[key] = value;
        }
    }
}
