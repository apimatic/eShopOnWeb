using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>The <c>Maxio:</c> configuration section. No value is hard-coded.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool TryParseEnvironment(string? value, out ServerEnvironment environment)
    {
        environment = ServerEnvironment.Us;
        if (string.Equals(value?.Trim(), "US", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(value?.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
        {
            environment = ServerEnvironment.Eu;
            return true;
        }
        return false;
    }

    /// <summary>Returns the name of the first missing/invalid key, or null when the settings are usable.</summary>
    public string? FirstProblem()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return $"{SECTION}:{nameof(ApiKey)} is not configured";
        if (!TryParseEnvironment(Environment, out _)) return $"{SECTION}:{nameof(Environment)} must be US or EU";
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            return $"{SECTION}:{nameof(Subdomain)} is not configured (and {SECTION}:{nameof(BaseUrl)} is not set)";
        return null;
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client (a singleton: the options are built once, when it is first resolved,
    /// so a rotated key needs a restart) and refuses to start the host when the settings are unusable.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SECTION);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => s.FirstProblem() is null, "The Maxio settings are missing or invalid.")
            .ValidateOnStart();

        // Fail fast with the name of the offending key (never a value).
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        var problem = settings.FirstProblem();
        if (problem is not null)
            throw new InvalidOperationException($"{problem}. Set it via user-secrets or an environment variable before starting the app.");

        MaxioSettings.TryParseEnvironment(settings.Environment, out var environment);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Environment = environment;
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the 30 s call budget is in MaxioGateway
                options.Retry = new RetryOptions { MaxRetries = 2 };
                options.Logging = options.Logging with { LogRequestBody = false };

                var production = options.Server.Production;
                if (environment == ServerEnvironment.Eu)
                {
                    if (!string.IsNullOrWhiteSpace(settings.Subdomain)) production.Eu.Site = settings.Subdomain!;
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) production.Eu.BaseUrl = settings.BaseUrl!;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(settings.Subdomain)) production.Us.Site = settings.Subdomain!;
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) production.Us.BaseUrl = settings.BaseUrl!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddHttpContextAccessor();
        services.AddScoped<MaxioGateway>();
        services.AddScoped<PlanCatalog>();
        services.AddScoped<BillingService>();
        return services;
    }
}
