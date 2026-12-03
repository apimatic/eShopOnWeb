using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio:" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client from configuration. Throws at start-up when a credential part is missing,
    /// so a deployment fault is not discovered as an AuthSchemeException on the first request.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store before starting the app.");
        }
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store before starting the app.");
        }

        var environment = ResolveEnvironment(settings.Environment, out var known);

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(10);               // per attempt; the 30 s call budget is in MaxioGateway
            options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };

            var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl;
            if (environment == ServerEnvironment.Eu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (baseUrl is not null) { options.Server.Production.Eu.BaseUrl = baseUrl; }
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (baseUrl is not null) { options.Server.Production.Us.BaseUrl = baseUrl; }
            }
        });

        if (!known)
        {
            Console.Error.WriteLine("warn: Maxio:Environment is not 'us' or 'eu'; using the US environment (the site is selected by Maxio:Subdomain).");
        }
        return services;
    }

    internal static ServerEnvironment ResolveEnvironment(string? value, out bool known)
    {
        known = true;
        if (string.Equals(value?.Trim(), "eu", StringComparison.OrdinalIgnoreCase)) { return ServerEnvironment.Eu; }
        if (string.Equals(value?.Trim(), "us", StringComparison.OrdinalIgnoreCase)) { return ServerEnvironment.Us; }
        known = false;
        return ServerEnvironment.Us;
    }
}

