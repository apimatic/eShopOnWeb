using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The <c>Maxio:</c> configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Total budget for one inbound request's Maxio work.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = new MaxioSettings
        {
            ApiKey = configuration[$"{SectionName}:ApiKey"],
            Subdomain = configuration[$"{SectionName}:Subdomain"],
            Environment = configuration[$"{SectionName}:Environment"],
            BaseUrl = configuration[$"{SectionName}:BaseUrl"],
        };
        settings.Validate();
        return settings;
    }

    /// <summary>Refuses to start when a required setting is missing (never echoes values).</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Set it with user-secrets or the environment.");
        ResolveEnvironment();
    }

    public ServerEnvironment ResolveEnvironment() =>
        Environment!.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Maxio:Environment must be US or EU."),
        };

    public void Apply(MaxioAdvancedBillingClientOptions options)
    {
        options.Environment = ResolveEnvironment();
        options.BasicAuth = new BasicAuthCredentials { Username = ApiKey!, Password = "x" };
        options.Server.Production.Us.Site = Subdomain!;
        options.Server.Production.Eu.Site = Subdomain!;
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = BaseUrl;
            options.Server.Production.Eu.BaseUrl = BaseUrl;
        }
        options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded by CallBudget
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration); // fails fast at startup
        services.AddMaxioAdvancedBillingClient(options => settings.Apply(options))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        services.AddScoped<BillingService>();
        return services;
    }
}
