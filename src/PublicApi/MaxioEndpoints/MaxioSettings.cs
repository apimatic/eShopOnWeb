using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// The <c>Maxio:</c> configuration section. Nothing here has a default value: credentials come from
/// configuration (user-secrets / environment), never from a file in the repository.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>False when Environment was set to something other than Us or Eu.</summary>
    public bool EnvironmentRecognized =>
        string.IsNullOrWhiteSpace(Environment)
        || Environment.Trim().Equals("Us", StringComparison.OrdinalIgnoreCase)
        || Environment.Trim().Equals("Eu", StringComparison.OrdinalIgnoreCase);

    public bool UseEu => Environment?.Trim().Equals("Eu", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Reads and validates the section; throws so the host refuses to start when it is incomplete.</summary>
    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = new MaxioSettings();
        configuration.GetSection(SECTION).Bind(settings);
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the environment before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.BaseUrl) && string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).");
        }

        return settings;
    }

    public MaxioAdvancedBillingClientOptions ToClientOptions()
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            // The API key is the Basic-auth user name; Maxio documents the password as the literal x.
            BasicAuth = new BasicAuthCredentials { Username = ApiKey!.Trim(), Password = "x" },
            Environment = UseEu ? ServerEnvironment.Eu : ServerEnvironment.Us,
            // Per attempt. The endpoint-level budget is enforced by MaxioGateway.
            Timeout = TimeSpan.FromSeconds(15),
            Retry = new RetryOptions { MaxRetries = 2 },
        };

        if (!string.IsNullOrWhiteSpace(Subdomain))
        {
            options.Server.Production.Us.Site = Subdomain.Trim();
            options.Server.Production.Eu.Site = Subdomain.Trim();
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            // Used verbatim as the API's base address.
            options.Server.Production.Us.BaseUrl = BaseUrl.Trim();
            options.Server.Production.Eu.BaseUrl = BaseUrl.Trim();
        }

        return options;
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static MaxioSettings AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var built = settings.ToClientOptions();
            options.BasicAuth = built.BasicAuth;
            options.Environment = built.Environment;
            options.Timeout = built.Timeout;
            options.Retry = built.Retry;
            options.Server = built.Server;
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        services.AddScoped<MaxioGateway>();
        services.AddScoped<MaxioClaimStore>();
        services.AddScoped<BillingService>();
        return settings;
    }
}
