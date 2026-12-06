using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout of one Maxio call; the whole request is bounded by <see cref="MaxioBilling.RequestBudget"/>.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(12);

    // Maxio's own basic-auth contract: the API key is the username and the password is the constant "x".
    private const string BASIC_AUTH_PASSWORD = "x";

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast: refuse to start when a credential part is missing or blank. Only key names are reported, never values.
        Require(settings.ApiKey, "Maxio:ApiKey");
        Require(settings.Subdomain, "Maxio:Subdomain");
        Require(settings.Environment, "Maxio:Environment");
        var environment = ParseEnvironment(settings.Environment!);

        services.AddSingleton(settings);
        // The options are built once, when the singleton client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = environment;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = BASIC_AUTH_PASSWORD };
                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
                options.Timeout = AttemptTimeout;
                options.Retry = new RetryOptions { MaxRetries = 2 };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<MaxioBilling>();
        return services;
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{key} is not configured. Set it with user-secrets or the environment before starting the app.");
        }
    }

    private static ServerEnvironment ParseEnvironment(string value)
    {
        if (string.Equals(value.Trim(), "US", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (string.Equals(value.Trim(), "EU", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;
        throw new InvalidOperationException("Maxio:Environment must be US or EU.");
    }
}
