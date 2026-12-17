using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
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

        ConfigureBilling(configuration, services);
    }

    private static void ConfigureBilling(IConfiguration configuration, IServiceCollection services)
    {
        var maxioSection = configuration.GetSection(MaxioBillingSettings.SectionName);
        var maxioSettings = maxioSection.Get<MaxioBillingSettings>() ?? new MaxioBillingSettings();
        MaxioBillingSettings.Validate(maxioSettings);

        services.Configure<MaxioBillingSettings>(maxioSection);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = ServerEnvironment.Us;
            options.BasicAuth = new BasicAuthCredentials
            {
                Username = maxioSettings.ApiKey,
                Password = "x"
            };
            options.Timeout = TimeSpan.FromSeconds(10);
            options.Retry = new RetryOptions
            {
                MaxRetries = 2,
                Delay = TimeSpan.FromMilliseconds(500),
                BackoffFactor = 2,
                MaxJitter = TimeSpan.FromMilliseconds(250)
            };
            options.Logging = new LoggingOptions
            {
                LogRequestHeaders = false,
                LogResponseHeaders = false,
                LogRequestBody = false
            };

            if (!string.IsNullOrWhiteSpace(maxioSettings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = maxioSettings.BaseUrl.Trim();
            }
            else
            {
                options.Server.Production.Us.Site = maxioSettings.Subdomain.Trim();
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
    }
}
