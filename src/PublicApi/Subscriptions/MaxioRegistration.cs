using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioRegistration
{
    public const string EnvironmentVariableName = "MAXIO_ENVIRONMENT";

    /// <summary>
    /// Maps the documented MAXIO_* environment variables into the Maxio: section.
    /// Values come only from the process environment; no value is stored in the repo.
    /// </summary>
    public static void AddEnvironmentSettings(IConfigurationBuilder configuration)
    {
        var values = new Dictionary<string, string?>
        {
            [$"{MaxioSettings.SectionName}:ApiKey"] = Environment.GetEnvironmentVariable("MAXIO_API_KEY"),
            [$"{MaxioSettings.SectionName}:Subdomain"] = Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"),
            [$"{MaxioSettings.SectionName}:ProductFamilyHandle"] = Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY"),
            [$"{MaxioSettings.SectionName}:BaseUrl"] = Environment.GetEnvironmentVariable("MAXIO_BASE_URL")
        };

        configuration.AddInMemoryCollection(
            values.Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
                  .ToDictionary(pair => pair.Key, pair => pair.Value));
    }

    public static ServerEnvironment ResolveServerEnvironment()
    {
        var configured = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(configured)) return ServerEnvironment.Us;

        if (configured.Equals("us", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (configured.Equals("eu", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;

        // Name only — never echo the value.
        throw new InvalidOperationException(
            $"{EnvironmentVariableName} must be 'us' or 'eu' when set.");
    }

    /// <summary>
    /// Shared by DI and by tests that build the SDK client over a stub HttpClient.
    /// The callback runs once, when the client is first resolved.
    /// </summary>
    public static void ConfigureOptions(MaxioSettings settings, MaxioAdvancedBillingClientOptions options)
    {
        var environment = ResolveServerEnvironment();
        options.Environment = environment;

        // Maxio Chargify Basic auth: username = API key, password = literal "x" (SDK map).
        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey,
            Password = "x"
        };

        // Per-attempt bound only; the whole request also carries its own cancellation token.
        options.Timeout = TimeSpan.FromSeconds(4);
        options.Retry = new RetryOptions
        {
            MaxRetries = 1,
            Delay = TimeSpan.FromMilliseconds(250),
            MaxJitter = TimeSpan.FromMilliseconds(50)
        };

        if (environment == ServerEnvironment.Eu)
        {
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Eu.Site = settings.Subdomain;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain;
        }

        // Never log bodies (customer first/last name and email are PII); the DI
        // extension fills LoggerFactory after this callback, disabling {API}_LOG.
        options.Logging = options.Logging with
        {
            LogRequestBody = false,
            RedactedKeys = options.Logging.RedactedKeys
                .Concat(new[] { "email", "first_name", "last_name", "reference", "customer_reference" })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
        };
    }

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        settings.ValidateOrThrow();

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options => ConfigureOptions(settings, options))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
