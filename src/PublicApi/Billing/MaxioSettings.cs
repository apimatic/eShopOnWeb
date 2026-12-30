using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Maxio settings, bound from the "Maxio" configuration section.</summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    /// <summary>Optional override, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ParseEnvironment() =>
        Enum.TryParse<ServerEnvironment>(Environment?.Trim(), ignoreCase: true, out var env)
            ? env
            : throw new InvalidOperationException("Maxio:Environment must be 'Us' or 'Eu'.");

    /// <summary>Fails startup, naming the offending key (never its value).</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or environment.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or environment.");
        ParseEnvironment();
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var env = settings.ParseEnvironment();
            options.Environment = env;
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the call budget is enforced by MaxioGateway
            options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials
            {
                Username = settings.ApiKey,
                Password = "x"
            };
            var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
            if (env == ServerEnvironment.Us)
            {
                options.Server.Production.Us.Site = settings.Subdomain;
                if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain;
                if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<MaxioGateway>();
        services.AddSingleton<Turns>();
        services.AddScoped<BillingService>();
        return services;
    }
}
