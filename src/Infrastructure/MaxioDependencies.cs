using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure;

/// <summary>
/// Wires the Maxio Advanced Billing subscription-billing capability. Called only by hosts that
/// serve the capability (PublicApi) — never by the Web host.
/// </summary>
public static class MaxioDependencies
{
    public static void ConfigureServices(IConfiguration configuration, IServiceCollection services)
    {
        var maxio = configuration.GetSection("Maxio").Get<MaxioOptions>() ?? new MaxioOptions();

        // Credential fail-fast: refuse to start when a required setting is missing or blank, rather
        // than discovering it as an AuthSchemeException on the first call in production. The message
        // names the missing configuration key; it never echoes a value.
        if (string.IsNullOrWhiteSpace(maxio.ApiKey))
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Supply it via the MAXIO_API_KEY environment variable, " +
                ".NET user-secrets (Maxio:ApiKey), or your secret store before starting the app.");

        if (string.IsNullOrWhiteSpace(maxio.Subdomain) && string.IsNullOrWhiteSpace(maxio.BaseUrl))
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Supply it via the MAXIO_SITE_SUBDOMAIN environment variable, " +
                ".NET user-secrets (Maxio:Subdomain), or set Maxio:BaseUrl as a full override, before starting the app.");

        if (string.IsNullOrWhiteSpace(maxio.ProductFamilyHandle))
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured. Supply it via the MAXIO_DEFAULT_PRODUCT_FAMILY " +
                "environment variable or .NET user-secrets (Maxio:ProductFamilyHandle) before starting the app.");

        var environment = ParseEnvironment(maxio.Environment);

        services.AddSingleton(maxio);

        // AddMaxioAdvancedBillingClient registers the SDK client as a singleton over its own named
        // HttpClient; the configure callback runs once, when the client is first resolved, and the
        // options object is captured in the singleton — a rotated API key takes effect only on
        // process restart (restart to rotate).
        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = environment;

                // HTTP Basic: the username is the Maxio (Chargify) API key; the password is the constant "x".
                options.BasicAuth = new BasicAuthCredentials { Username = maxio.ApiKey, Password = "x" };

                // Per-attempt timeout. The scope's writes are POST, so the SDK never resends them on a
                // transport failure or a 500 (only 408/425/429/503 are resent on any method); ambiguous
                // writes are settled app-side by re-reading, never by SDK retry.
                options.Timeout = TimeSpan.FromSeconds(30);

                // The API declares no sandbox environment (Us/Eu only): test traffic is kept off live
                // systems by the site subdomain. Maxio:BaseUrl, when set, is used verbatim as the base
                // address instead of the derived https://{site}.chargify.com template.
                if (!string.IsNullOrWhiteSpace(maxio.Subdomain))
                {
                    options.Server.Production.Us.Site = maxio.Subdomain;
                    options.Server.Production.Eu.Site = maxio.Subdomain;
                }
                if (!string.IsNullOrWhiteSpace(maxio.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = maxio.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = maxio.BaseUrl;
                }

                // Sensitive-data posture: CreateCustomer carries name/email (PII). LogRequestBody stays
                // off (the default); AddMaxioAdvancedBillingClient supplies the container's
                // ILoggerFactory, so the app's logging configuration governs; and
                // MAXIO_ADVANCED_BILLING_LOG=trace must never be set on a build that can carry these
                // fields (it forces unredacted body logging with no code change).
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton with an infinite handler lifetime; recycle pooled
                // connections on a timer so a DNS change (provider failover) is picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
    }

    private static ServerEnvironment ParseEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || string.Equals(value, "Us", StringComparison.OrdinalIgnoreCase))
            return ServerEnvironment.Us;
        if (string.Equals(value, "Eu", StringComparison.OrdinalIgnoreCase))
            return ServerEnvironment.Eu;
        throw new InvalidOperationException(
            $"Maxio:Environment '{value}' is not recognized. The SDK declares only 'Us' (default) and 'Eu'.");
    }
}