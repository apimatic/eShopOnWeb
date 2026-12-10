using System;
using System.Collections.Generic;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and the billing service. Refuses to start (throws) when a required
    /// setting is missing or blank, instead of failing on the first request.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.ApiKey)}");
        if (string.IsNullOrWhiteSpace(settings.Subdomain)) missing.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.Subdomain)}");
        if (string.IsNullOrWhiteSpace(settings.Environment)) missing.Add($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.Environment)}");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Maxio is not configured. Set " + string.Join(", ", missing) +
                " (user-secrets or environment variables) before starting the app.");
        }

        ServerEnvironment environment;
        if (string.Equals(settings.Environment!.Trim(), "US", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Us;
        else if (string.Equals(settings.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Eu;
        else throw new InvalidOperationException($"{MaxioSettings.SectionName}:{nameof(MaxioSettings.Environment)} must be US or EU.");

        var apiKey = settings.ApiKey!.Trim();
        var subdomain = settings.Subdomain!.Trim();
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl;

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = apiKey, Password = "x" };
            // Timeout bounds ONE attempt; the whole call is bounded by BillingService's budget token.
            options.Timeout = TimeSpan.FromSeconds(20);
            if (baseUrl is not null)
            {
                options.Server.Production.Us.BaseUrl = baseUrl;
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = subdomain;
                options.Server.Production.Eu.Site = subdomain;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<IBillingService, BillingService>();
        return services;
    }
}
