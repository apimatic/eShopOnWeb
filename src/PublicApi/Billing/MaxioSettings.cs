using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The <c>Maxio:</c> configuration section. Nothing here has a default value: the host refuses to start
/// when a required key is missing or blank.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public ServerEnvironment ServerEnvironment =>
        string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : ServerEnvironment.Us;

    /// <summary>Throws (naming the key, never the value) when the configuration cannot work.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store before starting the app.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (expected US or EU).");
        if (!string.Equals(Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Binds <c>Maxio:*</c>, validates it at startup and registers the SDK client and the billing service.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = settings.ServerEnvironment;
                // The Maxio API key is the Basic-auth username; the password is the literal "x".
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Us.Site = settings.Subdomain;
                    options.Server.Production.Eu.Site = settings.Subdomain;
                }

                // Maxio:BaseUrl, when set, is used verbatim as the API's base address.
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }

                options.Timeout = TimeSpan.FromSeconds(10);              // per attempt
                options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };
                // Explicit factory: request bodies (customer e-mail) are never logged and the
                // MAXIO_ADVANCED_BILLING_LOG variable cannot force body logging on.
                options.Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
