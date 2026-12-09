using System;
using System.Net.Http;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Hooks;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio settings, bound from the "Maxio:" configuration section. No value is hard-coded or stored in the repo:
/// they come from user-secrets / environment / deployment configuration.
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
    /// Validates the Maxio settings (the host refuses to start when one is missing) and registers the singleton SDK
    /// client plus the billing service. The options are built once, when the client is first resolved, so a rotated
    /// key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (US or EU).");

        ServerEnvironment environment;
        if (string.Equals(settings.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase))
            environment = ServerEnvironment.Us;
        else if (string.Equals(settings.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            environment = ServerEnvironment.Eu;
        else
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");

        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey!,
                Password = "x" // Maxio's protocol constant: the API key is the user name, the password is "x"
            };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrEmpty(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }

            options.Timeout = TimeSpan.FromSeconds(30); // per attempt; each handler also runs under a total deadline
            options.Logging = options.Logging with { LogRequestBody = false };
            options.Hooks =
            [
                // Keeps the body of a refused call so the 4xx we answer can carry Maxio's reason.
                SdkHook.OnResponse(async (response, context, ct) =>
                {
                    var holder = MaxioErrorCapture.Current.Value;
                    if (holder != null && (int)response.StatusCode >= 400 && response.Content != null)
                    {
                        await response.Content.LoadIntoBufferAsync();
                        holder.Body = await response.Content.ReadAsStringAsync(ct);
                    }
                })
            ];
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<BillingService>();
        return services;
    }
}
