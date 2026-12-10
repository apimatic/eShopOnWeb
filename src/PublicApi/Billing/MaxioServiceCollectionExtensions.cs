using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout for one Maxio request.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Total budget for one inbound request, across every Maxio call it makes.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(60);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast: the host refuses to start when Maxio is not configured. Values are never echoed.
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (expected US or EU).");
        if (string.IsNullOrWhiteSpace(settings.Subdomain) && string.IsNullOrWhiteSpace(settings.BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");

        var environment = settings.Environment.Trim().ToUpperInvariant() switch
        {
            "US" => ServerEnvironment.Us,
            "EU" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException("Maxio:Environment must be US or EU.")
        };

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.Timeout = AttemptTimeout;
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // verbatim override, nothing derived from the subdomain
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
            }
        });

        services.AddHttpContextAccessor();
        services.AddScoped<ClaimStore>();
        services.AddScoped<BillingService>();
        return services;
    }
}
