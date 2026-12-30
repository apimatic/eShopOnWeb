using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override; used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ParseEnvironment() =>
        string.IsNullOrWhiteSpace(Environment)
            ? ServerEnvironment.Us
            : Enum.TryParse<ServerEnvironment>(Environment.Trim(), true, out var e)
                ? e
                : throw new InvalidOperationException("Maxio:Environment must be 'Us' or 'Eu'.");

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or your secret store.");
        ParseEnvironment();
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL.");
    }
}

public static class MaxioServiceExtensions
{
    /// <summary>Registers the Maxio SDK client and the billing gateway; refuses to start on bad settings.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // fail fast at startup

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var env = settings.ParseEnvironment();
                options.Environment = env;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt
                var hasOverride = !string.IsNullOrWhiteSpace(settings.BaseUrl);
                if (env == ServerEnvironment.Eu)
                {
                    if (hasOverride) options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                    else options.Server.Production.Eu.Site = settings.Subdomain!;
                }
                else
                {
                    if (hasOverride) options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                    else options.Server.Production.Us.Site = settings.Subdomain!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        services.AddSingleton<MaxioBilling>();
        return services;
    }
}
