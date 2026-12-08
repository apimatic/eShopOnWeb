using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioRegistration
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast: refuse to boot rather than discover a missing secret on the first call.
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or the environment.");
        var environment = (settings.Environment ?? "US").Trim().ToUpperInvariant();
        if (environment is not ("US" or "EU"))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !Uri.IsWellFormedUriString(settings.BaseUrl, UriKind.Absolute))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");

        services.AddSingleton(settings);
        services.AddTransient<MaxioErrorCaptureHandler>();
        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15); // per attempt; whole-call budget is enforced in MaxioBilling
                // The SDK resends PUT/DELETE on its own by default; those writes are reconciled by the app instead.
                options.Retry = new RetryOptions
                {
                    IdempotentMethods = [HttpMethod.Get, HttpMethod.Head, HttpMethod.Options],
                };
                var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl!.Trim();
                if (environment == "EU")
                {
                    options.Environment = ServerEnvironment.Eu;
                    options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                    if (baseUrl is not null) options.Server.Production.Eu.BaseUrl = baseUrl;
                }
                else
                {
                    options.Environment = ServerEnvironment.Us;
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                    if (baseUrl is not null) options.Server.Production.Us.BaseUrl = baseUrl;
                }
            })
            .AddHttpMessageHandler<MaxioErrorCaptureHandler>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<MaxioBilling>();
        return services;
    }
}
