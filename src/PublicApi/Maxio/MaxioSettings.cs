using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override, used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds the <c>Maxio:</c> section, refuses to start when a setting is missing or invalid,
    /// and registers the single long-lived SDK client plus the billing service.
    /// The options are captured once, so a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        var environment = Validate(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded by MaxioBillingService
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

            var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
            if (environment == ServerEnvironment.Eu)
            {
                if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
                else options.Server.Production.Eu.Site = settings.Subdomain!;
            }
            else
            {
                if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
                else options.Server.Production.Us.Site = settings.Subdomain!;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }

    private static ServerEnvironment Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the environment before starting the app.");
        if (string.IsNullOrWhiteSpace(s.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (expected US or EU).");

        var env = s.Environment.Trim();
        ServerEnvironment? parsed =
            string.Equals(env, "US", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Us :
            string.Equals(env, "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : null;
        if (parsed == null)
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");

        if (!string.IsNullOrWhiteSpace(s.BaseUrl))
        {
            if (!Uri.TryCreate(s.BaseUrl.Trim(), UriKind.Absolute, out _))
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");
        }
        else if (string.IsNullOrWhiteSpace(s.Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        }
        return parsed;
    }
}

/// <summary>A refusal the endpoints turn into a 4xx (or 5xx) answer with a reason.</summary>
public class MaxioException : Exception
{
    public int StatusCode { get; }
    public MaxioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
