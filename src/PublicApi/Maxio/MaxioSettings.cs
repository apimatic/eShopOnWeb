using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Binds the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is the API base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (so the host refuses to start) when a required part is missing or blank.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Use 'Us' or 'Eu'.");
        if (!IsEu && !IsUs)
            throw new InvalidOperationException("Maxio:Environment must be 'Us' or 'Eu'.");
    }

    public bool IsEu => string.Equals(Environment?.Trim(), "Eu", StringComparison.OrdinalIgnoreCase);
    public bool IsUs => string.Equals(Environment?.Trim(), "Us", StringComparison.OrdinalIgnoreCase);
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client. The options are built once, when the client is first resolved,
    /// so a rotated key takes effect after a restart. Missing settings stop the host at startup.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt; the endpoint budget bounds the whole call
            var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
            if (settings.IsEu)
            {
                options.Environment = ServerEnvironment.Eu;
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            else
            {
                options.Environment = ServerEnvironment.Us;
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
            }
        });
        services.AddSingleton<MaxioGateway>();
        services.AddScoped<ClaimStore>();
        services.AddScoped<PlanCatalogue>();
        services.AddScoped<BillingService>();
        services.AddScoped<AdminBillingService>();
        return services;
    }
}
