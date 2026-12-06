using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio:" configuration section (keys ApiKey, Subdomain, Environment, BaseUrl).</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool TryParseEnvironment(string? value, out ServerEnvironment environment)
    {
        environment = ServerEnvironment.Us;
        if (string.Equals(value?.Trim(), "US", StringComparison.OrdinalIgnoreCase)) { environment = ServerEnvironment.Us; return true; }
        if (string.Equals(value?.Trim(), "EU", StringComparison.OrdinalIgnoreCase)) { environment = ServerEnvironment.Eu; return true; }
        return false;
    }

    public static bool IsValid(MaxioSettings s) =>
        !string.IsNullOrWhiteSpace(s.ApiKey)
        && !string.IsNullOrWhiteSpace(s.Subdomain)
        && TryParseEnvironment(s.Environment, out _);
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        // Fail fast: the host refuses to start when a credential/setting is missing or blank.
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(MaxioSettings.IsValid,
                "Maxio:ApiKey, Maxio:Subdomain and Maxio:Environment (US or EU) must be configured (user-secrets or environment).")
            .ValidateOnStart();

        // The client is a singleton; options are built once when it is first resolved (rotation needs a restart).
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var s = section.Get<MaxioSettings>() ?? new MaxioSettings();
            if (!MaxioSettings.IsValid(s))
                throw new InvalidOperationException("Maxio settings are missing; set Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment.");
            MaxioSettings.TryParseEnvironment(s.Environment, out var env);
            options.Environment = env;
            options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
            options.Server.Production.Us.Site = s.Subdomain!;
            options.Server.Production.Eu.Site = s.Subdomain!;
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = s.BaseUrl;
                options.Server.Production.Eu.BaseUrl = s.BaseUrl;
            }
            options.Timeout = TimeSpan.FromSeconds(10);               // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 };
            // Personal data (customer name/email) is sent: never log bodies, and arm no env-var logging.
            options.Logging = options.Logging with { LogRequestBody = false };
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
