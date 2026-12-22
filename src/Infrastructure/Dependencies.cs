using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure;

public static class Dependencies
{
    public static void ConfigureServices(IConfiguration configuration, IServiceCollection services)
    {
        ConfigureMaxioBilling(configuration, services);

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
    /// Registers the Maxio Advanced Billing integration. Credentials and catalog selection
    /// come exclusively from the "Maxio" configuration section (Maxio:ApiKey, Maxio:Subdomain,
    /// Maxio:ProductFamilyHandle, optional Maxio:BaseUrl override) - never from code - so the
    /// same build can run against any Maxio site. The HTTP client is configured lazily so that
    /// every configuration source (user-secrets, environment variables, ...) is in effect.
    /// </summary>
    private static void ConfigureMaxioBilling(IConfiguration configuration, IServiceCollection services)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));

        services.AddHttpClient(MaxioBillingClient.HttpClientName, (serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;

            client.BaseAddress = options.ResolveBaseUrl();

            if (!string.IsNullOrWhiteSpace(options.ApiKey))
            {
                // Maxio Billing API authenticates with HTTP Basic: the API key is the username
                // and "X" is the password.
                var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:X"));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            }

            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        });

        services.AddTransient(serviceProvider => new MaxioBillingClient(
            serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioBillingClient.HttpClientName),
            serviceProvider.GetRequiredService<IAppLogger<MaxioBillingClient>>()));

        services.AddScoped<IMaxioBillingService, MaxioBillingService>();
    }
}
