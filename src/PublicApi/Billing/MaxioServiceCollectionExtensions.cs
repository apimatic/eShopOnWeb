using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds the <c>Maxio:</c> section, refuses to start when it is unusable, and registers the Maxio SDK client
    /// plus the billing service.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        var environment = Validate(settings);

        // Credentials are read once, here; rotating them needs a process restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            // The Maxio API key is the Basic-auth user name; the password is the fixed value "x".
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Environment = environment;
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole request is bounded in BillingService

            var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl;
            if (environment == ServerEnvironment.Eu)
            {
                if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
                else options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            }
            else
            {
                if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
                else options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddHttpContextAccessor();
        services.AddScoped<BillingService>();
        return services;
    }

    private static ServerEnvironment Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(s.BaseUrl) && string.IsNullOrWhiteSpace(s.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL.");

        var env = s.Environment?.Trim();
        if (string.IsNullOrEmpty(env) || env.Equals("US", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (env.Equals("EU", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;
        throw new InvalidOperationException("Maxio:Environment must be US or EU.");
    }
}
