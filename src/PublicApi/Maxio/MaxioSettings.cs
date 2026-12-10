using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsEu(string? environment) => string.Equals(environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
    public static bool IsUs(string? environment) => string.Equals(environment?.Trim(), "US", StringComparison.OrdinalIgnoreCase);

    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return "Maxio:ApiKey is not configured.";
        if (string.IsNullOrWhiteSpace(s.Subdomain)) return "Maxio:Subdomain is not configured.";
        if (!IsUs(s.Environment) && !IsEu(s.Environment)) return "Maxio:Environment must be 'US' or 'EU'.";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            return "Maxio:BaseUrl must be an absolute URL when set.";
        return null;
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Registers the Maxio SDK client and billing service. The host refuses to start on missing settings.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => MaxioSettings.Validate(s) is null, "Invalid Maxio configuration (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment, Maxio:BaseUrl).")
            .ValidateOnStart();

        // Fail fast with the name of the offending key (never its value).
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        var problem = MaxioSettings.Validate(settings);
        if (problem is not null) throw new InvalidOperationException(problem);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the endpoint budget is enforced by MaxioBillingService
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            if (MaxioSettings.IsEu(settings.Environment))
            {
                options.Environment = ServerEnvironment.Eu;
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            else
            {
                options.Environment = ServerEnvironment.Us;
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
