using System;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

        var payPalSection = configuration.GetSection(PayPalOptions.SectionName);
        services.Configure<PayPalOptions>(options =>
        {
            options.ClientId = payPalSection["ClientId"] ?? string.Empty;
            options.ClientSecret = payPalSection["ClientSecret"] ?? string.Empty;
            options.Environment = payPalSection["Environment"] ?? string.Empty;
            options.Currency = payPalSection["Currency"] ?? string.Empty;
            options.BaseUrl = payPalSection["BaseUrl"];
        });
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IPayPalClient>(sp => new PayPalClient(
            new HttpClient { Timeout = TimeSpan.FromSeconds(60) },
            sp.GetRequiredService<IOptions<PayPalOptions>>(),
            sp.GetRequiredService<ILogger<PayPalClient>>()));
        services.AddScoped<IPaymentService, PaymentService>();
    }
}
