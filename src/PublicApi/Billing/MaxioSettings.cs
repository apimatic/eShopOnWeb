using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio settings, bound from the "Maxio:" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout of the SDK; the whole request is bounded by <see cref="BillingService.TotalBudget"/>.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Binds and validates the Maxio settings (the host refuses to start when one is missing) and registers
    /// the Maxio SDK client as a singleton plus the billing service.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new MaxioSettings();
        configuration.GetSection(MaxioSettings.SECTION).Bind(settings);
        Validate(settings);

        var environment = settings.Environment!.Trim().ToUpperInvariant() == "EU" ? ServerEnvironment.Eu : ServerEnvironment.Us;

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.Timeout = AttemptTimeout;
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Logging = new LoggingOptions { LogRequestBody = false };

            var production = options.Server.Production;
            if (environment == ServerEnvironment.Eu)
            {
                if (!string.IsNullOrWhiteSpace(settings.Subdomain)) production.Eu.Site = settings.Subdomain!.Trim();
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) production.Eu.BaseUrl = settings.BaseUrl!;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(settings.Subdomain)) production.Us.Site = settings.Subdomain!.Trim();
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) production.Us.BaseUrl = settings.BaseUrl!;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<BillingService>();
        return services;
    }

    private static void Validate(MaxioSettings settings)
    {
        static void Require(string? value, string key)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{MaxioSettings.SECTION}:{key} is not configured. Set it with dotnet user-secrets or your secret store before starting the app.");
        }

        Require(settings.ApiKey, nameof(MaxioSettings.ApiKey));
        Require(settings.Environment, nameof(MaxioSettings.Environment));
        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
            Require(settings.Subdomain, nameof(MaxioSettings.Subdomain));

        var env = settings.Environment!.Trim().ToUpperInvariant();
        if (env != "US" && env != "EU")
            throw new InvalidOperationException($"{MaxioSettings.SECTION}:{nameof(MaxioSettings.Environment)} must be US or EU.");
    }
}
