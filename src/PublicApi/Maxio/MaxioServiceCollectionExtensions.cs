using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout. The whole handler is bounded by <see cref="BillingService.Budget"/>.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // The host refuses to start when a setting is missing or invalid (the message names the key, not the value).
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The options object is built once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
            if (!MaxioSettings.TryValidate(settings, out var error))
            {
                throw new InvalidOperationException(error);
            }

            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Timeout = AttemptTimeout;

            var useUs = string.Equals(settings.Environment!.Trim(), "US", StringComparison.OrdinalIgnoreCase);
            options.Environment = useUs ? ServerEnvironment.Us : ServerEnvironment.Eu;
            if (useUs)
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<MaxioGateway>();
        services.AddScoped<MaxioClaimStore>();
        services.AddScoped<BillingService>();
        return services;
    }
}

internal class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings options) =>
        MaxioSettings.TryValidate(options, out var error) ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(error);
}
