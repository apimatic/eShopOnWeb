using System;
using System.Collections.Generic;
using System.Linq;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings bound from the "Maxio:" configuration section. Values come from user-secrets or the deployment's
/// secret store, never from files in the repository.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    public bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns the names of the problems (never values); empty when valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey))
            problems.Add("Maxio:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(Subdomain))
            problems.Add("Maxio:Subdomain is not configured");
        if (!string.IsNullOrWhiteSpace(Environment)
            && !string.Equals(Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            problems.Add("Maxio:Environment must be US or EU");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out var uri)
                 && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)))
            problems.Add("Maxio:BaseUrl must be an absolute http(s) URL");
        return problems;
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds and validates the Maxio settings (the host refuses to start when they are unusable) and
    /// registers the single long-lived SDK client. The options are built once, when the client is first
    /// resolved, so a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => s.Validate().Count == 0, "The Maxio configuration section is invalid.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                var problems = settings.Validate();
                if (problems.Count > 0)
                    throw new InvalidOperationException(string.Join("; ", problems));

                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; endpoints add a total budget
                // customer calls carry personal data: never log request bodies
                options.Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions { LogRequestBody = false };

                var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
                if (settings.IsEu)
                {
                    options.Environment = ServerEnvironment.Eu;
                    options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                    if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
                }
                else
                {
                    options.Environment = ServerEnvironment.Us;
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                    if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<WriteClaimStore>();
        services.AddScoped<BillingService>();
        return services;
    }

    /// <summary>Resolves the client once so a construction failure stops the host at startup.</summary>
    public static void ValidateMaxioBillingAtStartup(this IServiceProvider provider)
    {
        _ = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
        _ = provider.GetRequiredService<MaxioAdvancedBillingClient>();
    }
}
