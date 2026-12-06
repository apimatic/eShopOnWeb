using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout; the whole-call budget is <see cref="MaxioBillingService.CallBudget"/>.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(20);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast: the host refuses to start when a credential part is missing or blank.
        var problems = settings.Validate();
        if (problems.Count > 0)
            throw new InvalidOperationException(
                "Maxio configuration is invalid: " + string.Join("; ", problems) +
                ". Set the Maxio:* keys via user-secrets or the environment before starting.");

        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.Environment = settings.ServerEnvironment;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = AttemptTimeout;
                options.Retry = new RetryOptions { MaxRetries = 2 };
                // The CreateCustomer body carries a name and an email: never log request bodies.
                options.Logging = new LoggingOptions { LogRequestBody = false };

                var site = settings.Subdomain!.Trim();
                if (settings.ServerEnvironment == MaxioAdvancedBilling.Servers.ServerEnvironment.Eu)
                {
                    options.Server.Production.Eu.Site = site;
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
                else
                {
                    options.Server.Production.Us.Site = site;
                    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<ClaimStore>();
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
