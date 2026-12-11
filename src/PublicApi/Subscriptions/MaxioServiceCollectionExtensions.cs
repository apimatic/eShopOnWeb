using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout of every Maxio call. The whole request is additionally bounded by the service.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(30);

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        // Refuse to start when a credential/setting is missing or blank.
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(MaxioSettings.IsValid,
                "Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle must all be configured " +
                "(Maxio:BaseUrl, when set, must be an absolute URL).")
            .ValidateOnStart();

        // Options are built once, when the singleton client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var s = section.Get<MaxioSettings>() ?? new MaxioSettings();
            options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey ?? string.Empty, Password = "x" };
            options.Timeout = AttemptTimeout;
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Server.Production.Us.Site = s.Subdomain ?? string.Empty;
            options.Server.Production.Eu.Site = s.Subdomain ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = s.BaseUrl;
                options.Server.Production.Eu.BaseUrl = s.BaseUrl;
            }
            // Request bodies carry personal data: never log them (LogRequestBody stays off).
            // LoggingOptions.LogRequestBody keeps its default (off).
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
