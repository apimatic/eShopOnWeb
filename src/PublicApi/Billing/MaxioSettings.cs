using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class MaxioSettings
{
    public const string SectionName = "Maxio";
    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioRegistration
{
    /// <summary>Binds the Maxio: section, fails fast on missing settings and registers the SDK client and billing service.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (set it with dotnet user-secrets or your secret store).");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (set it with dotnet user-secrets or your secret store).");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");

        // The SDK has only US/EU members; a sandbox is a separate site chosen by Subdomain, so any other value means US.
        var environment = string.Equals(settings.Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase)
            ? ServerEnvironment.Eu
            : ServerEnvironment.Us;

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey.Trim(), Password = "x" };
            options.Environment = environment;
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt; migrations can take 10s+
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Server.Production.Us.Site = settings.Subdomain.Trim();
            options.Server.Production.Eu.Site = settings.Subdomain.Trim();
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim as the API's base address.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<ClaimStore>();
        services.AddScoped<BillingService>();
        return services;
    }
}
