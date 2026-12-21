using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure;

public static class Dependencies
{
    public static void ConfigureServices(IConfiguration configuration, IServiceCollection services)
    {
        bool useOnlyInMemoryDatabase = false;
        if (configuration["UseOnlyInMemoryDatabase"] != null)
        {
            useOnlyInMemoryDatabase = bool.Parse(configuration["UseOnlyInMemoryDatabase"]!);
        }

        if (useOnlyInMemoryDatabase)
        {
            services.AddDbContext<CatalogContext>(c =>
               c.UseInMemoryDatabase("Catalog"));
         
            services.AddDbContext<AppIdentityDbContext>(options =>
                options.UseInMemoryDatabase("Identity"));
        }
        else
        {
            // use real database
            // Requires LocalDB which can be installed with SQL Server Express 2016
            // https://www.microsoft.com/en-us/download/details.aspx?id=54284
            services.AddDbContext<CatalogContext>(c =>
                c.UseSqlServer(configuration.GetConnectionString("CatalogConnection")));

            // Add Identity DbContext
            services.AddDbContext<AppIdentityDbContext>(options =>
                options.UseSqlServer(configuration.GetConnectionString("IdentityConnection")));
        }
    }

    /// <summary>
    /// Registers the Maxio Advanced Billing client and the subscription service. Called only
    /// by hosts that expose the subscription capability (PublicApi) — the Web host is unaffected.
    /// </summary>
    /// <remarks>
    /// Fail-fast (maxio-advanced-billing-plan.md §5 row 1): the SDK checks credential presence,
    /// never content — a blank key would be "configured" and only fail as an AuthSchemeException/401
    /// on the first call in production. So the host refuses to start when a required key is missing
    /// or whitespace. The message names the configuration key and never echoes a value.
    /// </remarks>
    public static void ConfigureMaxioServices(IConfiguration configuration, IServiceCollection services)
    {
        var maxioSection = configuration.GetSection("Maxio");
        var options = maxioSection.Get<MaxioOptions>();

        if (options is null || string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it via the MAXIO_API_KEY environment variable, " +
                ".NET user-secrets, or your secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio:ProductFamilyHandle is not configured. Set it via the MAXIO_DEFAULT_PRODUCT_FAMILY " +
                "environment variable, .NET user-secrets, or your secret store before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(options.Subdomain) && string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured and no Maxio:BaseUrl override is set. Set the site " +
                "subdomain via the MAXIO_SITE_SUBDOMAIN environment variable, .NET user-secrets, or your " +
                "secret store (or provide Maxio:BaseUrl) before starting the app.");
        }

        services.Configure<MaxioOptions>(maxioSection);

        // The configure callback runs once, when the singleton client is first resolved, and the
        // options object is captured in the singleton — a rotated key does not take effect until
        // the process restarts (plan §5 row 2). Credentials are supplied in code from the Maxio:
        // section; the SDK's own environment-variable fallback is deliberately not used.
        services.AddMaxioAdvancedBillingClient(clientOptions =>
            {
                clientOptions.Environment = ServerEnvironment.Us;

                // HTTP Basic: the username is the Maxio Chargify API key; the password is the
                // constant "x" (sdk-map "Servers & auth" — the SDK's documented credential shape,
                // not a deployment secret).
                clientOptions.BasicAuth = new BasicAuthCredentials
                {
                    Username = options.ApiKey,
                    Password = "x"
                };

                // Per-attempt timeout; the SDK's retry loop bounds a whole call and the endpoint's
                // request-abort token bounds the caller's wait (plan §5 row 3). POSTs additionally
                // carry MaxRetries = 0 per call, so writes are never resent (plan §5 row 4).
                clientOptions.Timeout = TimeSpan.FromSeconds(30);

                // Server selection: the Production group, Us environment. The subdomain fills the
                // {site} template (https://{site}.chargify.com); Maxio:BaseUrl, when set, is used
                // verbatim as the base-address override — the lever that keeps test traffic on the
                // sandbox site (the SDK declares no sandbox environment; plan §5 row 8).
                if (!string.IsNullOrWhiteSpace(options.BaseUrl))
                {
                    clientOptions.Server.Production.Us.BaseUrl = options.BaseUrl;
                }
                else
                {
                    clientOptions.Server.Production.Us.Site = options.Subdomain!;
                }
            })
            // Per-attempt observability on the SDK's own named client: method + path + status,
            // no query strings, no request headers or bodies (the scope carries customer PII —
            // plan §5 rows 6–7). Response headers (any provider request-id echo) at Debug.
            .AddHttpMessageHandler<MaxioRequestLoggingHandler>();

        services.AddTransient<MaxioRequestLoggingHandler>();
        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();
    }
}
