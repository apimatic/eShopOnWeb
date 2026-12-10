using System;
using System.Net.Http;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    public static IServiceCollection AddBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        var problem = settings.Validate();
        if (problem != null)
        {
            // fail fast at startup rather than on the first call
            throw new InvalidOperationException(problem + ". Set it with 'dotnet user-secrets' or an environment variable (Maxio__...).");
        }

        services.AddSingleton(settings);

        var inMemory = bool.TryParse(configuration["UseOnlyInMemoryDatabase"], out var m) && m;
        if (inMemory)
        {
            services.AddDbContext<BillingContext>(o => o.UseInMemoryDatabase("Billing"));
        }
        else
        {
            services.AddDbContext<BillingContext>(o => o.UseSqlServer(configuration.GetConnectionString("CatalogConnection")));
        }

        // Singleton client: options are captured once, so a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var useEu = settings.Environment!.Trim().Equals("eu", StringComparison.OrdinalIgnoreCase);
            options.Environment = useEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            options.Timeout = TimeSpan.FromSeconds(15); // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddScoped<BillingService>();
        return services;
    }
}
