using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed class MaxioBillingSettings
{
    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }
}

public static class MaxioBillingServiceCollectionExtensions
{
    private const string HttpClientName = "MaxioAdvancedBillingClient";

    public static IServiceCollection AddMaxioSubscriptionBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<MaxioBillingSettings>()
            .Bind(configuration.GetSection("Maxio"))
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ApiKey), "Maxio:ApiKey is required.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.Subdomain), "Maxio:Subdomain is required.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(settings => settings.BaseUrl is null ||
                (Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps),
                "Maxio:BaseUrl must be an absolute HTTPS URL when supplied.")
            .ValidateOnStart();

        var region = ParseRegion(configuration["MAXIO_ENVIRONMENT"]);

        services.AddHttpClient(HttpClientName, client => client.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .SetHandlerLifetime(System.Threading.Timeout.InfiniteTimeSpan);

        services.AddSingleton(serviceProvider =>
        {
            var settings = serviceProvider.GetRequiredService<IOptions<MaxioBillingSettings>>().Value;
            var sdkOptions = new MaxioAdvancedBillingClientOptions
            {
                Environment = region,
                BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                },
                Timeout = TimeSpan.FromSeconds(5),
                Retry = new RetryOptions { MaxRetries = 1 },
                Logging = new LoggingOptions
                {
                    LoggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>(),
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    LogRequestBody = false
                }
            };

            if (settings.BaseUrl is not null)
            {
                if (region == ServerEnvironment.Eu)
                {
                    sdkOptions.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
                else
                {
                    sdkOptions.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
            }
            else if (region == ServerEnvironment.Eu)
            {
                sdkOptions.Server.Production.Eu.Site = settings.Subdomain;
            }
            else
            {
                sdkOptions.Server.Production.Us.Site = settings.Subdomain;
            }

            var httpClient = serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, sdkOptions);
        });

        services.AddScoped<MaxioSubscriptionBillingService>();
        return services;
    }

    private static ServerEnvironment ParseRegion(string? region) => region?.Trim().ToUpperInvariant() switch
    {
        "US" => ServerEnvironment.Us,
        "EU" => ServerEnvironment.Eu,
        _ => throw new InvalidOperationException("MAXIO_ENVIRONMENT must identify the US or EU hosting region.")
    };
}
