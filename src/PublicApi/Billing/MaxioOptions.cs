using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings bound from the "Maxio" configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override; used verbatim as the API's base address when set.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioOptions Read(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        return new MaxioOptions
        {
            ApiKey = section["ApiKey"],
            Subdomain = section["Subdomain"],
            Environment = section["Environment"],
            BaseUrl = section["BaseUrl"],
        };
    }

    public bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    /// <summary>Throws (so the host refuses to start) when a required setting is missing or invalid.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");
        var env = Environment?.Trim();
        if (!string.IsNullOrEmpty(env) &&
            !env.Equals("US", StringComparison.OrdinalIgnoreCase) && !env.Equals("EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is not a valid absolute URL.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioOptions.Read(configuration);
        settings.Validate();
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(20); // per attempt; the whole call is bounded in BillingRunner
                options.Retry = new RetryOptions { MaxRetries = 1 };
                options.Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                var site = settings.Subdomain?.Trim() ?? "";
                if (settings.IsEu)
                {
                    options.Server.Production.Eu.Site = site;
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
                }
                else
                {
                    options.Server.Production.Us.Site = site;
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<BillingRunner>();
        services.AddScoped<ClaimStore>();
        services.AddScoped<PlanCatalog>();
        services.AddScoped<BillingService>();
        return services;
    }
}
