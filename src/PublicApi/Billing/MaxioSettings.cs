using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Refuses to start the host when a required setting is missing (never echoes a value).</summary>
    public ServerEnvironment ValidateAndGetEnvironment()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the configuration provider before starting the app.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set). Set one of them before starting the app.");
        if (string.IsNullOrWhiteSpace(Environment))
            return ServerEnvironment.Us;
        if (Enum.TryParse<ServerEnvironment>(Environment.Trim(), ignoreCase: true, out var env) && Enum.IsDefined(env))
            return env;
        throw new InvalidOperationException("Maxio:Environment must be 'Us' or 'Eu'.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds <c>Maxio:</c>, validates it at startup and registers the SDK client and the billing gateway.
    /// The options object is built once, when the singleton client is first resolved.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        var environment = settings.ValidateAndGetEnvironment();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = environment;
                options.Timeout = TimeSpan.FromSeconds(20); // per attempt; the gateway adds an overall deadline
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Logging = options.Logging with { LogRequestBody = false };

                var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
                if (environment == ServerEnvironment.Eu)
                {
                    if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
                    if (!string.IsNullOrWhiteSpace(settings.Subdomain)) options.Server.Production.Eu.Site = settings.Subdomain.Trim();
                }
                else
                {
                    if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
                    if (!string.IsNullOrWhiteSpace(settings.Subdomain)) options.Server.Production.Us.Site = settings.Subdomain.Trim();
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<MaxioGateway>();
        return services;
    }
}
