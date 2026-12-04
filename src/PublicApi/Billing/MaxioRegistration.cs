using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioRegistration
{
    /// <summary>
    /// Binds the <c>Maxio:</c> section, refuses to start when a credential part is missing or blank,
    /// and registers the SDK client. The options object is built once, when the client is first
    /// resolved, so a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with dotnet user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with dotnet user-secrets or your secret store.");

        var environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.Environment))
        {
            environment = settings.Environment.Trim().ToLowerInvariant() switch
            {
                "us" or "sandbox" or "test" or "production" => ServerEnvironment.Us,
                "eu" => ServerEnvironment.Eu,
                _ => throw new InvalidOperationException("Maxio:Environment must be US or EU.")
            };
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !Uri.IsWellFormedUriString(settings.BaseUrl, UriKind.Absolute))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Environment = environment;
            if (environment == ServerEnvironment.Eu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }

            // Per-attempt timeout. The whole-call budget is enforced by MaxioGateway.
            options.Timeout = TimeSpan.FromSeconds(15);
            // Only reads are resent by the SDK; a cancel (DELETE) or update (PUT) is never silently repeated.
            options.Retry = new RetryOptions
            {
                MaxRetries = 2,
                IdempotentMethods = [HttpMethod.Get, HttpMethod.Head],
            };
            // Explicit factory: the MAXIO_ADVANCED_BILLING_LOG variable can never switch on body logging.
            options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<MaxioGateway>();
        services.AddScoped<ClaimStore>();
        services.AddScoped<PlanCatalog>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<PlanAdminService>();
        return services;
    }
}
