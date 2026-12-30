using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout for every Maxio call.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);

        // Fail fast: the host refuses to start when a required Maxio setting is missing/blank.
        services.AddOptions<MaxioOptions>()
            .Bind(section)
            .Validate(o => MaxioOptions.IsValid(o, out _), "Maxio configuration is invalid or incomplete.")
            .ValidateOnStart();

        // Eager check so the failure message names the missing keys (not values).
        var eager = section.Get<MaxioOptions>() ?? new MaxioOptions();
        if (!MaxioOptions.IsValid(eager, out var error))
            throw new InvalidOperationException("Maxio configuration invalid: " + error +
                ". Set it via user-secrets or environment variables before starting.");

        // Singleton client: options are captured once, so a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var m = section.Get<MaxioOptions>()!;
            options.BasicAuth = new BasicAuthCredentials { Username = m.ApiKey!.Trim(), Password = "x" };
            options.Server.Production.Us.Site = m.Subdomain!.Trim();
            if (!string.IsNullOrWhiteSpace(m.BaseUrl))
                options.Server.Production.Us.BaseUrl = m.BaseUrl.Trim();
            options.Timeout = AttemptTimeout;
            options.Retry = new RetryOptions { MaxRetries = 2 }; // reads only; writes pass retries-off RequestOptions
            options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
        });

        services.AddSingleton<UserTurns>();
        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
