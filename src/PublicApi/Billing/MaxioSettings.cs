using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio:" configuration section. No values are defined in the repository.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static ServerEnvironment ParseEnvironment(string? value) =>
        string.Equals(value?.Trim(), "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : ServerEnvironment.Us;

    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            return "Maxio:ApiKey is not configured. Set it via user-secrets or the environment.";
        if (string.IsNullOrWhiteSpace(s.BaseUrl) && string.IsNullOrWhiteSpace(s.Subdomain))
            return "Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).";
        var env = s.Environment?.Trim();
        if (!string.Equals(env, "US", StringComparison.OrdinalIgnoreCase) && !string.Equals(env, "EU", StringComparison.OrdinalIgnoreCase))
            return "Maxio:Environment must be US or EU.";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl.Replace("{site}", "site"), UriKind.Absolute, out _))
            return "Maxio:BaseUrl is not a valid absolute URL.";
        return null;
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        // Fail the host start when a setting is missing or blank.
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => MaxioSettings.Validate(s) == null, "Maxio settings are missing or invalid (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment, Maxio:BaseUrl).")
            .ValidateOnStart();

        // The options are built once, when the singleton client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
            var error = MaxioSettings.Validate(settings);
            if (error != null) throw new InvalidOperationException(error);

            options.Environment = MaxioSettings.ParseEnvironment(settings.Environment);
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            var site = settings.Subdomain?.Trim() ?? string.Empty;
            options.Server.Production.Us.Site = site;
            options.Server.Production.Eu.Site = site;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
            }
            options.Timeout = TimeSpan.FromSeconds(30); // per attempt; the whole call is bounded in BillingService
            options.Logging = options.Logging with { LogRequestBody = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<BillingService>();
        return services;
    }
}
