using System;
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

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The <c>Maxio:</c> configuration section. Values come from configuration (user-secrets locally), never from code.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override; used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool TryParseEnvironment(string? value, out ServerEnvironment environment)
    {
        environment = ServerEnvironment.Default();
        if (string.IsNullOrWhiteSpace(value))
        {
            return true; // unset: SDK default
        }
        if (string.Equals(value.Trim(), ServerEnvironment.Us.Value, StringComparison.OrdinalIgnoreCase))
        {
            environment = ServerEnvironment.Us;
            return true;
        }
        if (string.Equals(value.Trim(), ServerEnvironment.Eu.Value, StringComparison.OrdinalIgnoreCase))
        {
            environment = ServerEnvironment.Eu;
            return true;
        }
        return false;
    }
}

public static class MaxioServiceCollectionExtensions
{
    private const string HttpClientName = "Maxio.AdvancedBilling";

    /// <summary>
    /// Registers one long-lived Maxio client. The host refuses to start when the credentials are blank
    /// (ValidateOnStart); the options are captured once when the client is first resolved, so a rotated
    /// secret needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured (set it with dotnet user-secrets or the Maxio__ApiKey variable).")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain), "Maxio:Subdomain is not configured (set it with dotnet user-secrets or the Maxio__Subdomain variable).")
            .Validate(s => MaxioSettings.TryParseEnvironment(s.Environment, out _), "Maxio:Environment must be US or EU.")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            MaxioSettings.TryParseEnvironment(settings.Environment, out var environment);

            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = environment,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(20),
                Retry = new RetryOptions { MaxRetries = 2 },
                // Never log request bodies (customer data); an explicit factory also disarms the SDK's *_LOG variable.
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() },
            };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddSingleton<MaxioGateway>();
        services.AddSingleton<MaxioClaimStore>();
        services.AddSingleton<MaxioBilling>();
        return services;
    }
}
