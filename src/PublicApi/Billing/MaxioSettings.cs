using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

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

    /// <summary>Throws (so the host refuses to start) when a required setting is missing or blank.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or the environment.");
        if (!string.IsNullOrWhiteSpace(Environment)
            && !Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase)
            && !Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
    }

    public bool IsEu => Environment?.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase) == true;
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds the <c>Maxio:</c> section, fails fast on missing values and registers one long-lived SDK client.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.Timeout = TimeSpan.FromSeconds(30); // per attempt
            // Writes are never resent by the SDK; outcomes are reconciled by the application.
            options.Retry = new RetryOptions
            {
                MaxRetries = 2,
                IdempotentMethods = new[] { HttpMethod.Get, HttpMethod.Head, HttpMethod.Options }
            };
            options.Logging = new LoggingOptions { LogRequestBody = false };
            options.Hooks = new[] { BillingErrorCapture.Hook };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim as the API's base address.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        services.AddScoped<BillingService>();
        return services;
    }
}
