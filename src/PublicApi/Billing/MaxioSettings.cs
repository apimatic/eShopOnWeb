using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public ServerEnvironment ResolveEnvironment()
    {
        if (string.IsNullOrWhiteSpace(Environment))
        {
            return ServerEnvironment.Us;
        }

        return Environment.Trim().ToLowerInvariant() switch
        {
            "us" => ServerEnvironment.Us,
            "eu" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Maxio:Environment must be 'Us' or 'Eu'.")
        };
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client (a singleton, built once when first resolved) and refuses to start the host
    /// when a setting is missing. Secrets come from user-secrets or environment variables, never from files.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain), "Maxio:Subdomain is not configured.")
            .Validate(s =>
            {
                try { s.ResolveEnvironment(); return true; }
                catch (InvalidOperationException) { return false; }
            }, "Maxio:Environment must be 'Us' or 'Eu'.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
            var environment = settings.ResolveEnvironment();

            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(30); // per attempt; the endpoint budget bounds the whole call
            // customer names and e-mails travel in request bodies: never log them
            options.Logging = new LoggingOptions { LogRequestBody = false };

            var useBaseUrl = !string.IsNullOrWhiteSpace(settings.BaseUrl);
            if (environment == ServerEnvironment.Eu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (useBaseUrl) options.Server.Production.Eu.BaseUrl = settings.BaseUrl!; // verbatim override
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (useBaseUrl) options.Server.Production.Us.BaseUrl = settings.BaseUrl!; // verbatim override
            }
        });

        return services;
    }
}
