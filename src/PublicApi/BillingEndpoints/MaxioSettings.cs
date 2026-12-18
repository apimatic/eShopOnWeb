using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Settings read from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        return settings;
    }

    public ServerEnvironment ParseEnvironment() =>
        Environment!.Trim().ToLowerInvariant() switch
        {
            "us" => ServerEnvironment.Us,
            "eu" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.")
        };

    /// <summary>Fails fast, naming the missing key and never echoing a value.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it in user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it in user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Set it in user-secrets or the environment.");
        ParseEnvironment();
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");
    }

    public void Apply(MaxioAdvancedBillingClientOptions options)
    {
        var env = ParseEnvironment();
        options.Environment = env;
        options.BasicAuth = new BasicAuthCredentials { Username = ApiKey!.Trim(), Password = "x" };
        options.Timeout = TimeSpan.FromSeconds(10);
        var useBase = !string.IsNullOrWhiteSpace(BaseUrl);
        if (env == ServerEnvironment.Us)
        {
            options.Server.Production.Us.Site = Subdomain!.Trim();
            if (useBase) options.Server.Production.Us.BaseUrl = BaseUrl!;
        }
        else
        {
            options.Server.Production.Eu.Site = Subdomain!.Trim();
            if (useBase) options.Server.Production.Eu.BaseUrl = BaseUrl!;
        }
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration); // refuses to start when misconfigured
        services.AddMaxioAdvancedBillingClient(settings.Apply)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddSingleton<Converge>();
        services.AddSingleton<MaxioBillingService>();
        return services;
    }
}
