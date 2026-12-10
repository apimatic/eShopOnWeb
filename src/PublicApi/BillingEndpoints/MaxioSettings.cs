using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>The <c>Maxio:</c> configuration section. No value is defaulted or stored in the repository.</summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Fails fast (host start-up) naming the missing key; never echoes a value.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or your secret store.");
        if (!string.Equals(Environment, "us", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Environment, "eu", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl, when set, must be an absolute URL.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="MaxioSettings"/>, the singleton Maxio SDK client and <see cref="MaxioBillingService"/>.
    /// The options are built once, when the client is first resolved: a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        var eu = string.Equals(settings.Environment, "eu", StringComparison.OrdinalIgnoreCase);

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Used verbatim, instead of deriving an address from the subdomain.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
                options.Timeout = TimeSpan.FromSeconds(30); // per attempt; the total budget is in MaxioBillingService
                options.Retry = new RetryOptions { MaxRetries = 2 };
                options.Logging = new LoggingOptions { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
