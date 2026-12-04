using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (so the host refuses to start) when a required part is missing or blank.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Set it to US or EU.");
        ParseEnvironment(Environment);
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");
    }

    public static ServerEnvironment ParseEnvironment(string value) =>
        value.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Maxio:Environment must be US or EU.")
        };
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();   // fail fast at startup, never echoing a value

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var env = MaxioSettings.ParseEnvironment(settings.Environment!);
            options.Environment = env;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
            }
            options.Timeout = TimeSpan.FromSeconds(15);   // per attempt; the whole call is bounded by the service
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddMemoryCache();
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}

