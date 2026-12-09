using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Settings from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws when a required setting is missing or blank (names the key, never the value).</summary>
    public void Validate()
    {
        Require(ApiKey, "Maxio:ApiKey");
        Require(Subdomain, "Maxio:Subdomain");
        Require(Environment, "Maxio:Environment");
        ParseEnvironment();
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");
        }
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{key} is not configured. Set it via user-secrets or an environment variable (Maxio__{key.Substring(6)}).");
        }
    }

    public ServerEnvironment ParseEnvironment()
    {
        var v = Environment!.Trim();
        if (v.Equals("US", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (v.Equals("EU", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;
        throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout; the whole call is bounded by the billing service.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // refuse to start with missing credentials

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var environment = settings.ParseEnvironment();
            options.Environment = environment;
            options.Timeout = AttemptTimeout;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<BillingClaimStore>();
        services.AddScoped<BillingService>();
        return services;
    }
}
