using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The "Maxio:" configuration section. Values come from user-secrets or environment variables
/// (Maxio__ApiKey etc.); none of them is ever stored in the repository.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Validates the Maxio settings (the host refuses to start when one is missing) and registers the SDK client
    /// as a singleton. Credentials are captured once, so a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it in user-secrets or the Maxio__ApiKey environment variable.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it in user-secrets or the Maxio__Subdomain environment variable.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Set it in user-secrets or the Maxio__Environment environment variable.");
        if (!ServerEnvironment.TryGetKnownValue(settings.Environment.Trim().ToUpperInvariant(), out var environment) || environment is null)
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when it is set.");

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded in BillingService
            options.Retry = new RetryOptions { MaxRetries = 2 };

            var hasBaseUrl = !string.IsNullOrWhiteSpace(settings.BaseUrl);
            if (environment == ServerEnvironment.Eu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain;
                if (hasBaseUrl) options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain;
                if (hasBaseUrl) options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        return services;
    }
}
