using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Bound from the <c>Maxio:</c> configuration section.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            return "Maxio:ApiKey is not configured. Set it with user-secrets or the host's configuration provider.";
        if (string.IsNullOrWhiteSpace(s.BaseUrl) && string.IsNullOrWhiteSpace(s.Subdomain))
            return "Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).";
        if (!string.IsNullOrWhiteSpace(s.Environment) && ParseEnvironment(s.Environment) is null)
            return "Maxio:Environment must be 'Us' or 'Eu'.";
        return null;
    }

    public static ServerEnvironment? ParseEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return ServerEnvironment.Us;
        if (string.Equals(value.Trim(), "us", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (string.Equals(value.Trim(), "eu", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;
        return null;
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio settings (validated when the host starts) and the SDK client.
    /// The options are built once when the singleton client is first resolved.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .Validate(s => MaxioSettings.Validate(s) is null, "Maxio settings are missing or invalid (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment, Maxio:BaseUrl).")
            .ValidateOnStart();

        // Fail with the precise reason before the generic options message.
        var settings = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();
        var problem = MaxioSettings.Validate(settings);
        if (problem is not null)
            throw new InvalidOperationException(problem);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Environment = MaxioSettings.ParseEnvironment(settings.Environment)!;
            options.Timeout = TimeSpan.FromSeconds(15);          // per attempt
            options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim as the API base address.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            }
        });

        services.AddScoped<ClaimStore>();
        services.AddScoped<BillingService>();
        return services;
    }
}
