using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The <c>Maxio:</c> configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}

public static class MaxioRegistration
{
    /// <summary>
    /// Binds <c>Maxio:</c> settings (refusing to start when they are unusable) and registers the SDK client.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey),
                "Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain) || !string.IsNullOrWhiteSpace(s.BaseUrl),
                "Maxio:Subdomain is not configured (it is only optional when Maxio:BaseUrl is set).")
            .Validate(s => string.IsNullOrWhiteSpace(s.Environment)
                           || s.Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase)
                           || s.Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase),
                "Maxio:Environment must be US or EU.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Built once, when the client is first resolved: a rotated key needs a restart.
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey ?? string.Empty, Password = "x" };
                options.Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                options.Timeout = TimeSpan.FromSeconds(15);   // per attempt
                options.Retry = new RetryOptions { MaxRetries = 2 };
                options.Logging = options.Logging with { LogRequestBody = false };

                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Us.Site = settings.Subdomain;
                    options.Server.Production.Eu.Site = settings.Subdomain;
                }

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Used verbatim as the API's base address.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<ClaimStore>();
        services.AddScoped<BillingService>();
        return services;
    }
}
