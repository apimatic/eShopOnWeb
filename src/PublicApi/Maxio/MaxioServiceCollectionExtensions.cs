using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout of one Maxio HTTP attempt.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Registers the Maxio client and the subscription service. Throws (the host refuses to start)
    /// when a required Maxio setting is missing or malformed.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets, the Maxio__ApiKey environment variable or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) &&
            !(Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var baseUri) && (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute http(s) URL.");

        var environment = ParseEnvironment(configuration["MAXIO_ENVIRONMENT"]);

        services.AddSingleton(settings);
        services.AddSingleton<SubscriptionTurns>();
        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();

        // Built once, when the singleton client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = environment;
                options.Timeout = AttemptTimeout; // per attempt; the whole-call budget is enforced by the service
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Logging = options.Logging with { LogRequestBody = false };

                if (environment == ServerEnvironment.Eu)
                {
                    options.Server.Production.Eu.Site = settings.Subdomain!;
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                        options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                        options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        return services;
    }

    // The SDK has no "sandbox" environment: a sandbox is a separate site picked by Maxio:Subdomain
    // (and its API key), hosted in the US or EU region.
    private static ServerEnvironment ParseEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return ServerEnvironment.Default();
        return value.Trim().ToLowerInvariant() switch
        {
            "us" or "sandbox" or "production" or "live" => ServerEnvironment.Us,
            "eu" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("MAXIO_ENVIRONMENT is not recognized (expected US or EU)."),
        };
    }
}
