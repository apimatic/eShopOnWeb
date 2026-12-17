using System;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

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

        services.Configure<MaxioOptions>(options =>
        {
            var section = configuration.GetSection(MaxioOptions.SectionName);
            options.ApiKey = section["ApiKey"] ?? string.Empty;
            options.Subdomain = section["Subdomain"] ?? string.Empty;
            options.ProductFamilyHandle = section["ProductFamilyHandle"] ?? string.Empty;
            options.BaseUrl = section["BaseUrl"];
        });
        services.AddSingleton(sp =>
        {
            var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
            var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            return new MaxioApiClient(
                httpClient,
                sp.GetRequiredService<IOptions<MaxioOptions>>(),
                sp.GetRequiredService<ILogger<MaxioApiClient>>());
        });
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
    }
}
