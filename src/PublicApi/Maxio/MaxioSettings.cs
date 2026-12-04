using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings read from the "Maxio" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = new MaxioSettings();
        configuration.GetSection(SECTION).Bind(settings);

        // Every part of the credential is checked on its own; the host refuses to start otherwise.
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Set it to US or EU.");
        settings.Parse();
        return settings;
    }

    public ServerEnvironment Parse()
    {
        if (string.Equals(Environment!.Trim(), ServerEnvironment.Us.Value, StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (string.Equals(Environment!.Trim(), ServerEnvironment.Eu.Value, StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;
        throw new InvalidOperationException("Maxio:Environment must be US or EU.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Total time one request may spend talking to Maxio (covers every chained call and retry).</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration); // fails the host at startup
        var environment = settings.Parse();

        // The options are built once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Environment = environment;
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt; the whole call is bounded by CallBudget
            if (environment == ServerEnvironment.Eu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<MaxioClaimStore>();
        services.AddScoped<MaxioGateway>();
        services.AddScoped<PlanCatalog>();
        services.AddScoped<BillingService>();
        services.AddScoped<AdminBillingService>();
        return services;
    }
}
