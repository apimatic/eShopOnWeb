using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio settings, bound from the <c>Maxio:</c> configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set, used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout of one Maxio call, in seconds.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>Total time one endpoint may spend on Maxio, in seconds.</summary>
    public int TotalBudgetSeconds { get; set; } = 25;

    public ServerEnvironment ResolveEnvironment() =>
        string.IsNullOrWhiteSpace(Environment) || Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase)
            ? ServerEnvironment.Us
            : ServerEnvironment.Eu;

    /// <summary>Fails fast, naming the missing key (never its value).</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or environment configuration.");
        }
        if (string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or environment configuration.");
        }
        if (!string.IsNullOrWhiteSpace(Environment)
            && !Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase)
            && !Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        }
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL when set.");
        }
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client (singleton, options captured once) and the billing service.
    /// The host refuses to start when a required Maxio setting is missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = settings.ResolveEnvironment();
            options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

            if (options.Environment == ServerEnvironment.Eu)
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
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
