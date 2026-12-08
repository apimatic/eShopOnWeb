using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout of every Maxio call.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SECTION))
            .Validate(s => MaxioSettings.Validate(s) == null, "Invalid Maxio configuration (see the Maxio: section).")
            .ValidateOnStart();

        // Fail fast with a message naming the missing key (never its value).
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The client is built once, when first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var s = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
            var problem = MaxioSettings.Validate(s);
            if (problem != null) throw new InvalidOperationException(problem);

            options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
            options.Timeout = AttemptTimeout;
            var us = s.Environment!.Trim().Equals("US", StringComparison.OrdinalIgnoreCase);
            options.Environment = us ? ServerEnvironment.Us : ServerEnvironment.Eu;
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
            {
                if (us) options.Server.Production.Us.BaseUrl = s.BaseUrl!;
                else options.Server.Production.Eu.BaseUrl = s.BaseUrl!;
            }
            else if (us) options.Server.Production.Us.Site = s.Subdomain!.Trim();
            else options.Server.Production.Eu.Site = s.Subdomain!.Trim();
            // request bodies carry customer PII: never log them
            options.Logging = options.Logging with { LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<BillingService>();
        return services;
    }

    private sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
    {
        public ValidateOptionsResult Validate(string? name, MaxioSettings options)
        {
            var problem = MaxioSettings.Validate(options);
            return problem == null ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problem);
        }
    }
}
