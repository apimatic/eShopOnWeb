using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio:" configuration section. No defaults live in code or appsettings.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override: used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (refusing to start the host) when a required setting is missing or blank.</summary>
    public void Validate()
    {
        static void Need(string? value, string key)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{SectionName}:{key} is not configured. Set it via user-secrets or environment configuration before starting the app.");
        }
        Need(ApiKey, nameof(ApiKey));
        Need(Subdomain, nameof(Subdomain));
        Need(Environment, nameof(Environment));
        if (ParseEnvironment(Environment!) is null)
            throw new InvalidOperationException($"{SectionName}:{nameof(Environment)} must be US or EU.");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException($"{SectionName}:{nameof(BaseUrl)} must be an absolute http(s) URL when set.");
    }

    private static ServerEnvironment? ParseEnvironment(string value) => value.Trim().ToUpperInvariant() switch
    {
        "US" => ServerEnvironment.Us,
        "EU" => ServerEnvironment.Eu,
        _ => null,
    };

    public void Apply(MaxioAdvancedBillingClientOptions options)
    {
        var env = ParseEnvironment(Environment!)!;
        options.Environment = env;
        options.BasicAuth = new BasicAuthCredentials { Username = ApiKey!.Trim(), Password = "x" };
        options.Timeout = TimeSpan.FromSeconds(15);
        options.Retry = new RetryOptions { MaxRetries = 3 };
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? null : BaseUrl;
        if (env == ServerEnvironment.Us)
        {
            options.Server.Production.Us.Site = Subdomain!.Trim();
            if (baseUrl is not null) options.Server.Production.Us.BaseUrl = baseUrl;
        }
        else
        {
            options.Server.Production.Eu.Site = Subdomain!.Trim();
            if (baseUrl is not null) options.Server.Production.Eu.BaseUrl = baseUrl;
        }
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // fail fast at startup

        services.AddMaxioAdvancedBillingClient(options => settings.Apply(options))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        services.AddSingleton<Converge>();
        services.AddSingleton<MaxioGateway>();
        return services;
    }
}
