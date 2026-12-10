using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The "Maxio:" configuration section. No value is hard-coded; secrets come from user-secrets / environment.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override: used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Registers the Maxio SDK client and the billing service. Refuses to start when settings are missing.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store before starting the app.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store before starting the app.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (expected US or EU).");

        ServerEnvironment environment;
        if (settings.Environment.Trim().Equals("us", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Us;
        else if (settings.Environment.Trim().Equals("eu", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Eu;
        else throw new InvalidOperationException("Maxio:Environment must be US or EU.");

        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl;
        if (baseUrl != null && !(Uri.TryCreate(baseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL when set.");

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt; the whole request is bounded in BillingService
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain;
            options.Server.Production.Eu.Site = settings.Subdomain;
            if (baseUrl != null)
            {
                options.Server.Production.Us.BaseUrl = baseUrl;
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });
        services.AddScoped<BillingService>();
        return services;
    }
}
