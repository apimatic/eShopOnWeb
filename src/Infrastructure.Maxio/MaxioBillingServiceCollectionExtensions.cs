using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioBillingServiceCollectionExtensions
{
    public const string HttpClientName = "MaxioAdvancedBilling";

    /// <summary>
    /// Registers Maxio Advanced Billing as the <see cref="IBillingGateway"/>. The host refuses to
    /// start when a required <c>Maxio:</c> setting is missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey),
                "Maxio:ApiKey is not configured. Set it with user-secrets or the Maxio__ApiKey environment variable.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle),
                "Maxio:ProductFamilyHandle is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Subdomain) || !string.IsNullOrWhiteSpace(o.BaseUrl),
                "Neither Maxio:Subdomain nor Maxio:BaseUrl is configured.")
            .Validate(o => o.HasValidBaseUrl, "Maxio:BaseUrl must be an absolute http or https URL.")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton, so recycle connections to pick up DNS changes.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            // The factory's own logging writes full URLs, and customer references contain user names.
            // The SDK's logger, which masks query values, covers these calls.
            .RemoveAllLoggers();

        services.AddSingleton(provider => new MaxioAdvancedBillingClient(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName),
            CreateClientOptions(
                provider.GetRequiredService<IOptions<MaxioOptions>>().Value,
                provider.GetRequiredService<ILoggerFactory>())));

        services.AddSingleton<IBillingGateway, MaxioBillingGateway>();

        return services;
    }

    internal static MaxioAdvancedBillingClientOptions CreateClientOptions(MaxioOptions settings,
        ILoggerFactory loggerFactory)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
            // Per attempt. SubscriptionService bounds the whole request.
            Timeout = TimeSpan.FromSeconds(10),
            // Applies to the reads; each write turns retries off for itself.
            Retry = new RetryOptions { MaxRetries = 2 },
            Logging = new LoggingOptions { LoggerFactory = loggerFactory, LogRequestBody = false }
        };

        if (!string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            options.Server.Production.Us.Site = settings.Subdomain;
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }

        return options;
    }
}
