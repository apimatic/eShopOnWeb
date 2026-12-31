using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioBillingOptions
{
    public const string SectionName = "Maxio";

    [System.ComponentModel.DataAnnotations.Required]
    public string ApiKey { get; init; } = string.Empty;

    [System.ComponentModel.DataAnnotations.Required]
    public string Subdomain { get; init; } = string.Empty;

    [System.ComponentModel.DataAnnotations.Required]
    public string ProductFamilyHandle { get; init; } = string.Empty;

    public string? BaseUrl { get; init; }
}

public static class MaxioBillingRegistration
{
    public static void AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioBillingOptions>()
            .Bind(configuration.GetSection(MaxioBillingOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(
                settings => string.IsNullOrWhiteSpace(settings.BaseUrl) ||
                    (Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) &&
                     (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)),
                "Maxio:BaseUrl must be an absolute HTTP or HTTPS URL when configured.")
            .ValidateOnStart();

        var region = configuration["MAXIO_ENVIRONMENT"]?.Trim().ToLowerInvariant();
        var environment = region switch
        {
            "us" => ServerEnvironment.Us,
            "eu" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException(
                "MAXIO_ENVIRONMENT must select the configured Maxio US or EU region.")
        };

        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigureHttpClient(client => client.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .SetHandlerLifetime(System.Threading.Timeout.InfiniteTimeSpan);

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioBillingOptions>>().Value;
            var sdkOptions = new MaxioAdvancedBillingClientOptions
            {
                Environment = environment,
                BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                },
                Timeout = TimeSpan.FromSeconds(4),
                Retry = new RetryOptions
                {
                    MaxRetries = 1,
                    Delay = TimeSpan.FromMilliseconds(250),
                    BackoffFactor = 2,
                    MaxJitter = TimeSpan.FromMilliseconds(100)
                },
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    LogRequestBody = false
                }
            };

            if (environment == ServerEnvironment.Eu)
            {
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    sdkOptions.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                else
                    sdkOptions.Server.Production.Eu.Site = settings.Subdomain;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    sdkOptions.Server.Production.Us.BaseUrl = settings.BaseUrl;
                else
                    sdkOptions.Server.Production.Us.Site = settings.Subdomain;
            }

            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, sdkOptions);
        });
    }
}
