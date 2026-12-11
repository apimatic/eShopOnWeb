using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // fail fast: the host refuses to start without credentials
        services.AddSingleton(settings);

        var useInMemory = bool.TryParse(configuration["UseOnlyInMemoryDatabase"], out var m) && m;
        if (useInMemory)
            services.AddDbContext<BillingContext>(o => o.UseInMemoryDatabase("Billing"));
        else
            services.AddDbContext<BillingContext>(o => o.UseSqlServer(configuration.GetConnectionString("CatalogConnection")));

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var env = settings.Environment!.Trim().ToUpperInvariant() == "EU" ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.Environment = env;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(15);          // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 }; // idempotent verbs only; writes opt out per call
            options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // used verbatim as the API base address
                if (env == ServerEnvironment.Eu) options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
                else options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
            }
            else if (env == ServerEnvironment.Eu) options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            else options.Server.Production.Us.Site = settings.Subdomain!.Trim();
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
