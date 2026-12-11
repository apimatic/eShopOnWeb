using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// The "Maxio:" configuration section. Values come from configuration (user-secrets locally); nothing is hard-coded.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override: used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (so the host refuses to start) when a required setting is missing or blank.</summary>
    public void Validate()
    {
        static void Require(string? value, string key)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{SECTION}:{key} is not configured. Set it with dotnet user-secrets or your secret store.");
        }

        Require(ApiKey, nameof(ApiKey));
        Require(Subdomain, nameof(Subdomain));
        Require(Environment, nameof(Environment));
        ResolveEnvironment();
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException($"{SECTION}:{nameof(BaseUrl)} must be an absolute http(s) URL.");
    }

    public bool IsEu => ResolveEnvironment() == ServerEnvironment.Eu;

    private ServerEnvironment ResolveEnvironment() => Environment!.Trim().ToUpperInvariant() switch
    {
        "US" => ServerEnvironment.Us,
        "EU" => ServerEnvironment.Eu,
        _ => throw new InvalidOperationException($"{SECTION}:{nameof(Environment)} must be US or EU."),
    };

    public void Apply(MaxioAdvancedBillingClientOptions options)
    {
        options.BasicAuth = new BasicAuthCredentials { Username = ApiKey!, Password = "x" };
        options.Environment = ResolveEnvironment();
        options.Timeout = TimeSpan.FromSeconds(20); // per attempt; each handler also has a 60 s whole-call ceiling
        if (IsEu)
        {
            options.Server.Production.Eu.Site = Subdomain!.Trim();
            if (!string.IsNullOrWhiteSpace(BaseUrl)) options.Server.Production.Eu.BaseUrl = BaseUrl!.Trim();
        }
        else
        {
            options.Server.Production.Us.Site = Subdomain!.Trim();
            if (!string.IsNullOrWhiteSpace(BaseUrl)) options.Server.Production.Us.BaseUrl = BaseUrl!.Trim();
        }
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // fail fast: the host refuses to start on a missing/blank setting

        services.AddMaxioAdvancedBillingClient(options =>
        {
            settings.Apply(options);
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<BillingService>();
        return services;
    }
}
