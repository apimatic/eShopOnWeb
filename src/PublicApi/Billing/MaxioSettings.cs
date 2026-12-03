using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Validates the section. Throws (and so stops the host) when something is missing.</summary>
    public ServerEnvironment ResolveEnvironment()
    {
        var value = Environment?.Trim();
        if (string.IsNullOrEmpty(value) || value.Equals("sandbox", StringComparison.OrdinalIgnoreCase)
            || value.Equals("US", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Us;
        }
        if (value.Equals("EU", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Eu;
        }
        throw new InvalidOperationException("Maxio:Environment must be US or EU.");
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (set it with dotnet user-secrets or your secret store).");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (set it with dotnet user-secrets or your secret store).");
        ResolveEnvironment();
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // fail fast: the host refuses to start without credentials

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var environment = settings.ResolveEnvironment();
                options.Environment = environment;
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded in BillingService
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                var baseUrl = settings.BaseUrl?.Trim();
                var subdomain = settings.Subdomain?.Trim() ?? string.Empty;
                if (environment == ServerEnvironment.Eu)
                {
                    options.Server.Production.Eu.Site = subdomain;
                    if (!string.IsNullOrEmpty(baseUrl)) options.Server.Production.Eu.BaseUrl = baseUrl;
                }
                else
                {
                    options.Server.Production.Us.Site = subdomain;
                    if (!string.IsNullOrEmpty(baseUrl)) options.Server.Production.Us.BaseUrl = baseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        services.AddScoped<BillingService>();
        return services;
    }
}
