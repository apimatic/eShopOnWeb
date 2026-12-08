using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Settings read from the "Maxio:" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ResolveEnvironment()
    {
        return (Environment ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "eu" => ServerEnvironment.Eu,
            "" or "us" or "production" or "sandbox" or "test" => ServerEnvironment.Us,
            _ => throw new InvalidOperationException($"{SECTION}:Environment has an unrecognised value.")
        };
    }

    public bool TryValidate(out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            error = $"{SECTION}:ApiKey is not configured.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            error = $"{SECTION}:Subdomain is not configured (and {SECTION}:BaseUrl is not set).";
            return false;
        }
        try
        {
            ResolveEnvironment();
        }
        catch (InvalidOperationException ex)
        {
            error = ex.Message;
            return false;
        }
        return true;
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Total budget for everything one request does against Maxio.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SECTION))
            .Validate(s => s.TryValidate(out _), "The Maxio settings are missing or invalid (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment).")
            .ValidateOnStart();

        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigureHttpClient(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        // Built once when first resolved and captured by the singleton: a rotated secret takes effect on restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Environment = settings.ResolveEnvironment(),
                Timeout = TimeSpan.FromSeconds(30),
                // Reads may be resent by the SDK; the application owns every write retry (claims + reconciliation).
                Retry = new RetryOptions
                {
                    MaxRetries = 2,
                    IdempotentMethods = new[] { System.Net.Http.HttpMethod.Get, System.Net.Http.HttpMethod.Head }
                },
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false
                }
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                options.Server.Production.Us.Site = settings.Subdomain;
                options.Server.Production.Eu.Site = settings.Subdomain;
            }
            var httpClient = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>()
                .CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        return services;
    }
}
