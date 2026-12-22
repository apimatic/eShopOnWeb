using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Registration for the Maxio Advanced Billing integration. Only hosts that expose the
/// subscription-billing capability call this (PublicApi) — the Web host is unaffected.
/// </summary>
public static class MaxioDependencies
{
    public static void ConfigureServices(IConfiguration configuration, IServiceCollection services)
    {
        var section = configuration.GetSection("Maxio");

        // Credential fail-fast: refuse to start when a required setting is missing or blank,
        // rather than discovering it as an AuthSchemeException on the first call in production.
        // Messages name the config key; values are never echoed.
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(section["ApiKey"]))
        {
            missing.Add("Maxio:ApiKey");
        }

        if (string.IsNullOrWhiteSpace(section["Subdomain"]) && string.IsNullOrWhiteSpace(section["BaseUrl"]))
        {
            // Subdomain derives the base URL; BaseUrl is an optional verbatim override
            // that replaces the derivation. One or the other must be present.
            missing.Add("Maxio:Subdomain (or Maxio:BaseUrl)");
        }

        if (string.IsNullOrWhiteSpace(section["ProductFamilyHandle"]))
        {
            missing.Add("Maxio:ProductFamilyHandle");
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Maxio subscription billing is not configured. Missing or blank: {string.Join(", ", missing)}. " +
                "Set them via user-secrets, environment variables, or appsettings before starting the app.");
        }

        services.Configure<MaxioBillingOptions>(section);

        // The client is a singleton over its own named HttpClient (HttpClient.Timeout infinite);
        // options.Timeout is the only per-attempt bound. The configure callback runs once, when
        // the client is first resolved — a rotated secret therefore takes effect at restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var apiKey = section["ApiKey"]!;
                var subdomain = section["Subdomain"];
                var baseUrl = section["BaseUrl"];

                // All in-scope operations resolve through the Production server group; the SDK
                // declares no sandbox-specific environment — test traffic stays off live systems
                // because only the configured sandbox subdomain/BaseUrl is ever used.
                options.Environment = ServerEnvironment.Us;

                // HTTP Basic: the username is the Maxio Chargify API key; the password is literally "x".
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = apiKey,
                    Password = "x"
                };

                if (!string.IsNullOrWhiteSpace(baseUrl))
                {
                    // Optional verbatim override of the API base address.
                    options.Server.Production.Us.BaseUrl = baseUrl;
                }
                else
                {
                    options.Server.Production.Us.Site = subdomain!;
                }

                // Per-attempt bound: the 100 s default is far too long for a request path.
                // Writes (POST) get a single attempt (POST is not in the SDK's retried-method set);
                // GET reads retry up to 3 additional attempts within this per-attempt budget.
                options.Timeout = TimeSpan.FromSeconds(30);

                // Logging: LoggerFactory is filled from the container by AddMaxioAdvancedBillingClient.
                // LogRequestBody stays off (CreateCustomer carries personal data); request bodies
                // are never echoed by this code either.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton: recycle pooled connections so a DNS/failover
                // change is picked up without a restart.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();
    }
}