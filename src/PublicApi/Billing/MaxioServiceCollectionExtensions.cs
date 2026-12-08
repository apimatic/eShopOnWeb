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
    /// <summary>Per-attempt timeout of one Maxio call.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(20);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        Validate(settings);

        var environment = settings.Environment!.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase)
            ? ServerEnvironment.Eu
            : ServerEnvironment.Us;

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = environment;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = AttemptTimeout;
                // The application owns write retries (it re-reads to settle an unknown outcome),
                // so the SDK never resends a state-changing PUT/DELETE.
                options.Retry = new RetryOptions
                {
                    IdempotentMethods = [HttpMethod.Get, HttpMethod.Head, HttpMethod.Options],
                };

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Used verbatim: replaces the host template for both regions.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                    options.Server.Production.Eu.Site = settings.Subdomain!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<BillingService>();
        return services;
    }

    private static void Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or the Maxio__ApiKey environment variable.");
        if (string.IsNullOrWhiteSpace(s.Environment)
            || !(s.Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase)
                 || s.Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (string.IsNullOrWhiteSpace(s.Subdomain) && string.IsNullOrWhiteSpace(s.BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).");
    }
}
