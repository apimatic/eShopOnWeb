using System;
using Microsoft.EntityFrameworkCore;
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

        ConfigureMaxioBilling(configuration, services);
    }

    /// <summary>
    /// Registers the Maxio subscription-billing integration. Settings bind from the
    /// "Maxio" configuration section (Maxio:ApiKey, Maxio:Subdomain,
    /// Maxio:ProductFamilyHandle, Maxio:BaseUrl); when a value is not configured,
    /// the corresponding MAXIO_* environment variable is used as a fallback.
    /// </summary>
    private static void ConfigureMaxioBilling(IConfiguration configuration, IServiceCollection services)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.PostConfigure<MaxioOptions>(options =>
        {
            if (string.IsNullOrWhiteSpace(options.ApiKey))
            {
                options.ApiKey = Environment.GetEnvironmentVariable("MAXIO_API_KEY");
            }

            if (string.IsNullOrWhiteSpace(options.Subdomain))
            {
                options.Subdomain = Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN");
            }

            if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
            {
                options.ProductFamilyHandle = Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY");
            }
        });

        services.AddHttpClient<MaxioApiClient>(client => client.Timeout = TimeSpan.FromSeconds(60));
        services.AddSingleton<MaxioSiteDirectory>();
        services.AddScoped<Microsoft.eShopWeb.ApplicationCore.Interfaces.IMaxioBillingService, MaxioBillingService>();
    }
}
