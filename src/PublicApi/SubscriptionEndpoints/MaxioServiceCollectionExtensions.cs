using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        // Refuse to boot on a missing credential instead of failing on the first call.
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey),
                "Maxio:ApiKey is not configured. Set it via user-secrets, environment or your secret store.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle),
                "Maxio:ProductFamilyHandle is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain) || !string.IsNullOrWhiteSpace(s.BaseUrl),
                "Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).")
            .ValidateOnStart();

        // Options are captured once when the singleton client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                options.Environment = ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Production.Us.BaseUrl = s.BaseUrl!;
                else
                    options.Server.Production.Us.Site = s.Subdomain!;
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the service enforces the whole-call budget
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
