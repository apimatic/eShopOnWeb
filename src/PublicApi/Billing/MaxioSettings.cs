using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override: used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ResolveEnvironment() =>
        (Environment ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "us" or "production" or "sandbox" or "test" => ServerEnvironment.Us,
            "eu" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException(
                "Maxio:Environment must be one of: US, EU (also accepted: production, sandbox, test).")
        };

    /// <summary>Refuses to start the host when a required setting is missing. Never echoes values.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the Maxio__ApiKey environment variable.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (or set Maxio:BaseUrl).");
        ResolveEnvironment();
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client (a singleton: options are captured when first resolved, so a rotated
    /// key needs a process restart). Per attempt timeout 30 s, one retry.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var env = settings.ResolveEnvironment();
            options.Environment = env;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(30);
            options.Retry = new RetryOptions { MaxRetries = 1 };
            // Explicit factory: keeps MAXIO_ADVANCED_BILLING_LOG=trace from forcing body logging on.
            options.Logging = new LoggingOptions
            {
                LoggerFactory = LoggerFactory.Create(b => b.AddConsole().SetMinimumLevel(LogLevel.Warning)),
                LogRequestBody = false
            };
            var us = options.Server.Production.Us;
            var eu = options.Server.Production.Eu;
            if (env == ServerEnvironment.Us)
            {
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) us.BaseUrl = settings.BaseUrl!;
                else us.Site = settings.Subdomain!;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) eu.BaseUrl = settings.BaseUrl!;
                else eu.Site = settings.Subdomain!;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        return services;
    }
}
