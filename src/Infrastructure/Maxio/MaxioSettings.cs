using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for each Maxio call.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>Total budget for everything one HTTP request does against Maxio.</summary>
    public TimeSpan RequestBudget { get; set; } = TimeSpan.FromSeconds(45);
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds and validates the Maxio settings (the host refuses to start when a required key is
    /// missing/blank) and registers one long-lived Maxio client. Credentials are captured when the
    /// client is first resolved, so a rotated key needs a process restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        // Names of keys only; values are never echoed.
        RequireValue(settings.ApiKey, "Maxio:ApiKey");
        RequireValue(settings.Subdomain, "Maxio:Subdomain");
        RequireValue(settings.ProductFamilyHandle, "Maxio:ProductFamilyHandle");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) &&
            !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
                options.Timeout = settings.AttemptTimeout; // per attempt; the whole-call budget is enforced by the service
                options.Server.Production.Us.Site = settings.Subdomain;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        return services;
    }

    private static void RequireValue(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException(
                $"{key} is not configured. Set it via user-secrets or environment variables.");
        }
    }
}
