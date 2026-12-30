using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Settings bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client. Throws at startup when a required setting is missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (set it with user-secrets or the environment).");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (set it with user-secrets or the environment).");

        var hasBaseUrl = !string.IsNullOrWhiteSpace(settings.BaseUrl);
        var environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.Environment))
        {
            if (string.Equals(settings.Environment.Trim(), "eu", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Eu;
            else if (string.Equals(settings.Environment.Trim(), "us", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Us;
            else if (!hasBaseUrl)
                throw new InvalidOperationException("Maxio:Environment must be 'Us' or 'Eu' when Maxio:BaseUrl is not set.");
        }
        else if (!hasBaseUrl)
            throw new InvalidOperationException("Maxio:Environment is not configured (set it with user-secrets or the environment).");

        services.AddSingleton<Converge>();
        services.AddScoped<MaxioBillingService>();
        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Environment = environment;
                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (hasBaseUrl)
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                }
                options.Timeout = TimeSpan.FromSeconds(15);
                options.Retry = new RetryOptions { MaxRetries = 2 };
                options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        return services;
    }
}
