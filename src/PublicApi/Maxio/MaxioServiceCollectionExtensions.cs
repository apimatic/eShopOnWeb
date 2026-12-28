using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and the subscription service. The host refuses to start when
    /// the required <c>Maxio:</c> settings are missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => s.Validate().Length == 0,
                "Invalid Maxio configuration (Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle are required).")
            .ValidateOnStart();

        // Fail fast with a message naming the missing keys (values are never printed).
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        var problems = settings.Validate();
        if (problems.Length > 0)
            throw new InvalidOperationException("Maxio is not configured: " + string.Join("; ", problems) + ".");

        // The options object is built once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = settings;
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10);                       // per attempt
                options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };
                options.Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions { LogRequestBody = false };

                if (string.Equals(s.Environment, "EU", StringComparison.OrdinalIgnoreCase))
                {
                    options.Environment = ServerEnvironment.Eu;
                    options.Server.Production.Eu.Site = s.Subdomain!;
                    if (!string.IsNullOrWhiteSpace(s.BaseUrl)) options.Server.Production.Eu.BaseUrl = s.BaseUrl;
                }
                else
                {
                    options.Environment = ServerEnvironment.Us;
                    options.Server.Production.Us.Site = s.Subdomain!;
                    if (!string.IsNullOrWhiteSpace(s.BaseUrl)) options.Server.Production.Us.BaseUrl = s.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }

    /// <summary>
    /// Lets a deployment supply the Maxio settings through the plain MAXIO_* environment variables
    /// when the <c>Maxio:</c> keys themselves are not configured.
    /// </summary>
    public static void AddMaxioEnvironmentFallback(this IConfigurationBuilder configuration)
    {
        var map = new (string Key, string Variable)[]
        {
            ("Maxio:ApiKey", "MAXIO_API_KEY"),
            ("Maxio:Subdomain", "MAXIO_SITE_SUBDOMAIN"),
            ("Maxio:ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY"),
            ("Maxio:Environment", "MAXIO_ENVIRONMENT"),
        };
        var built = configuration.Build();
        var fallback = new System.Collections.Generic.Dictionary<string, string?>();
        foreach (var (key, variable) in map)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(built[key]) && !string.IsNullOrWhiteSpace(value))
                fallback[key] = value;
        }
        if (fallback.Count > 0) configuration.AddInMemoryCollection(fallback);
    }
}
