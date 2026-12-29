using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing. Settings bind from the <c>Maxio:</c> section; the host refuses to start when they are unusable.
    /// The SDK client is built once on first use and keeps the credential: a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);
        services.AddOptions<MaxioSettings>().Bind(section);

        // Fail fast at startup (not on the first request). Never echoes a value.
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        Validate(settings);

        services.AddSingleton<Settle>();
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var s = settings;
            options.Environment = ServerEnvironment.Us;
            options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Production.Us.BaseUrl = s.BaseUrl!; // verbatim
            else
                options.Server.Production.Us.Site = s.Subdomain!;
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the service enforces the total budget
            options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });
        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }

    private static void Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(s.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(s.Subdomain))
                throw new InvalidOperationException("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        }
        else if (!Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");
        }
    }
}
