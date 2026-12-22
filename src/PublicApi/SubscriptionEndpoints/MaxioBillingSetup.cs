using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Registers the Maxio Advanced Billing client and the subscription services, binding the
/// <c>Maxio:</c> configuration section and refusing to start when a required value is missing.
/// </summary>
public static class MaxioBillingSetup
{
    /// <summary>
    /// Per-attempt bound. This is NOT a whole-call budget: with the SDK's default retries a
    /// retryable read can attempt up to 4 times. The total the caller actually gets is bounded
    /// by <see cref="MaxioSubscriptionService"/>'s request-wide cancellation budget (45 s),
    /// which is the only whole-call bound in the stack.
    /// </summary>
    private static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(20);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // Credential/config fail-fast: the host refuses to boot when any required part is
        // missing or blank — a deployment fault must not surface as an AuthSchemeException on
        // the first production call. The password half of the Basic credential is a literal
        // the SDK contract documents, so only the configured values need checking.
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateDataAnnotations()
            .Validate(settings =>
                    !string.IsNullOrWhiteSpace(settings.Subdomain) ||
                    !string.IsNullOrWhiteSpace(settings.BaseUrl),
                "At least one of Maxio:Subdomain or Maxio:BaseUrl must be configured.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // The configure callback runs once, when the client is first resolved, and is
                // captured in the singleton client — a rotated key takes effect after a restart.
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

                options.Timeout = PerAttemptTimeout;
                options.Environment = ServerEnvironment.Us;

                // HTTP Basic: the username is the Maxio Chargify API key; the password is the
                // literal the SDK contract documents. Both halves are required.
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!,
                    Password = "x"
                };

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Optional override: used verbatim as the API base address.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                }
                else
                {
                    // Derive the base address from the site subdomain.
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton; recycle pooled connections so a DNS or
                // endpoint change is eventually picked up without a restart.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<MaxioSubscriptionService>();

        return services;
    }
}