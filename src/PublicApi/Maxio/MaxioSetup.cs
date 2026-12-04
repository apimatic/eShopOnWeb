using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioSetup
{
    /// <summary>
    /// Binds the Maxio: section, refuses to start when a required value is missing/blank, and registers
    /// the (singleton) Maxio client. The options are captured once; rotating a secret needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var maxio = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>() ?? new MaxioOptions();

        if (string.IsNullOrWhiteSpace(maxio.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (set it via user-secrets or the Maxio__ApiKey environment variable).");
        if (string.IsNullOrWhiteSpace(maxio.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (US or EU).");

        ServerEnvironment environment;
        if (string.Equals(maxio.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Us;
        else if (string.Equals(maxio.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Eu;
        else throw new InvalidOperationException("Maxio:Environment must be US or EU.");

        var baseUrl = string.IsNullOrWhiteSpace(maxio.BaseUrl) ? null : maxio.BaseUrl;
        if (baseUrl is null && string.IsNullOrWhiteSpace(maxio.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        if (baseUrl is not null && !Uri.TryCreate(baseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL.");

        services.AddSingleton(maxio);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = maxio.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt; the whole-request budget is MaxioCall.Budget
            if (baseUrl is not null)
            {
                options.Server.Production.Us.BaseUrl = baseUrl;
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = maxio.Subdomain!;
                options.Server.Production.Eu.Site = maxio.Subdomain!;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<ClaimStore>();
        services.AddScoped<PlanCatalog>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<AdminPlanService>();
        return services;
    }
}
