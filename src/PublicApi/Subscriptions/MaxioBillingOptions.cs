using System;
using System.ComponentModel.DataAnnotations;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioBillingOptions
{
    [Required]
    public string ApiKey { get; set; } = string.Empty;

    [Required]
    public string Subdomain { get; set; } = string.Empty;

    [Required]
    public string ProductFamilyHandle { get; set; } = string.Empty;

    public string? BaseUrl { get; set; }
}

public static class MaxioBillingServiceCollectionExtensions
{
    private const string HttpClientName = "MaxioAdvancedBilling";

    public static IServiceCollection AddMaxioSubscriptionBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ServerEnvironment serverEnvironment = ResolveServerEnvironment(configuration);

        services.AddOptions<MaxioBillingOptions>()
            .Bind(configuration.GetSection("Maxio"))
            .ValidateDataAnnotations()
            .Validate(options => Uri.IsWellFormedUriString(options.Subdomain, UriKind.RelativeOrAbsolute)
                && !options.Subdomain.Contains('/')
                && !options.Subdomain.Contains(':'),
                "Maxio:Subdomain must be a site subdomain, not a URL.")
            .Validate(options => string.IsNullOrWhiteSpace(options.BaseUrl)
                || Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp),
                "Maxio:BaseUrl must be an absolute HTTP or HTTPS URL when configured.")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, client =>
            client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(provider =>
        {
            var settings = provider.GetRequiredService<IOptions<MaxioBillingOptions>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = serverEnvironment,
                BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                },
                Timeout = TimeSpan.FromSeconds(10),
                Retry = new RetryOptions { MaxRetries = 2 },
                Logging = new LoggingOptions
                {
                    LoggerFactory = provider.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false
                }
            };

            if (serverEnvironment == ServerEnvironment.Us)
            {
                if (string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.Site = settings.Subdomain;
                }
                else
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
            }
            else if (serverEnvironment == ServerEnvironment.Eu)
            {
                if (string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Eu.Site = settings.Subdomain;
                }
                else
                {
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
            }
            else throw new InvalidOperationException("MAXIO_ENVIRONMENT is not supported by the SDK.");

            var httpClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        services.AddScoped<ICurrentEshopUser, CurrentEshopUser>();
        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);

        return services;
    }

    private static ServerEnvironment ResolveServerEnvironment(IConfiguration configuration)
    {
        string? configuredEnvironment = configuration["MAXIO_ENVIRONMENT"];
        if (string.IsNullOrWhiteSpace(configuredEnvironment))
        {
            return ServerEnvironment.Us;
        }

        if (Enum.TryParse(configuredEnvironment, ignoreCase: true, out ServerEnvironment environment)
            && Enum.IsDefined(environment))
        {
            return environment;
        }

        throw new InvalidOperationException("MAXIO_ENVIRONMENT must match a Maxio SDK server region.");
    }
}
