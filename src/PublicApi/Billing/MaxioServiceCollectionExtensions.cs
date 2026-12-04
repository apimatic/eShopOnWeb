using System;
using System.Linq;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds the Maxio: section, refuses to start when it is unusable, and registers the SDK client
    /// (one singleton; options are captured when it is first resolved) and the billing service.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        Validate(settings);

        var useEu = string.Equals(settings.Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Environment = useEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the endpoint-level budget bounds the whole call

                if (useEu)
                {
                    if (!string.IsNullOrWhiteSpace(settings.Subdomain)) options.Server.Production.Eu.Site = settings.Subdomain.Trim();
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(settings.Subdomain)) options.Server.Production.Us.Site = settings.Subdomain.Trim();
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<MaxioBillingService>();
        return services;
    }

    private static void Validate(MaxioSettings s)
    {
        var problems = new[]
        {
            string.IsNullOrWhiteSpace(s.ApiKey) ? "Maxio:ApiKey is not configured" : null,
            string.IsNullOrWhiteSpace(s.Subdomain) && string.IsNullOrWhiteSpace(s.BaseUrl)
                ? "Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set)" : null,
            !string.IsNullOrWhiteSpace(s.Environment)
                && !string.Equals(s.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(s.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase)
                ? "Maxio:Environment must be US or EU" : null,
            !string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl.Replace("{site}", "x"), UriKind.Absolute, out _)
                ? "Maxio:BaseUrl must be an absolute URL" : null,
        }.Where(p => p != null).ToList();

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Maxio billing is not configured: " + string.Join("; ", problems) +
                ". Set them via user-secrets, environment variables or another configuration source.");
        }
    }
}
