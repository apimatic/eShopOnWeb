using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Registers the Maxio SDK client from the "Maxio:" configuration section
/// (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment, Maxio:BaseUrl). Refuses to start when settings are unusable.
/// </summary>
public static class MaxioSetup
{
    public const string SectionName = "Maxio";

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var apiKey = configuration[$"{SectionName}:ApiKey"];
        var subdomain = configuration[$"{SectionName}:Subdomain"];
        var environmentName = configuration[$"{SectionName}:Environment"];
        var baseUrl = configuration[$"{SectionName}:BaseUrl"];

        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with dotnet user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(environmentName))
            throw new InvalidOperationException("Maxio:Environment is not configured (expected US or EU).");

        ServerEnvironment environment;
        if (string.Equals(environmentName.Trim(), "US", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Us;
        else if (string.Equals(environmentName.Trim(), "EU", StringComparison.OrdinalIgnoreCase)) environment = ServerEnvironment.Eu;
        else throw new InvalidOperationException("Maxio:Environment must be US or EU.");

        var hasBaseUrl = !string.IsNullOrWhiteSpace(baseUrl);
        if (hasBaseUrl && !Uri.TryCreate(baseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");
        if (!hasBaseUrl && string.IsNullOrWhiteSpace(subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = environment;
                options.BasicAuth = new BasicAuthCredentials { Username = apiKey, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(20); // per attempt
                // Only reads are resent by the SDK; every write is settled by the app against Maxio's own record.
                options.Retry = new RetryOptions
                {
                    MaxRetries = 2,
                    IdempotentMethods = [HttpMethod.Get, HttpMethod.Head],
                };
                if (environment == ServerEnvironment.Us)
                {
                    if (!string.IsNullOrWhiteSpace(subdomain)) options.Server.Production.Us.Site = subdomain!;
                    if (hasBaseUrl) options.Server.Production.Us.BaseUrl = baseUrl!;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(subdomain)) options.Server.Production.Eu.Site = subdomain!;
                    if (hasBaseUrl) options.Server.Production.Eu.BaseUrl = baseUrl!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
