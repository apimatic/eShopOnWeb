using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>The <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public ServerEnvironment ServerEnvironment =>
        string.IsNullOrWhiteSpace(Environment)
            ? ServerEnvironment.Us
            : Environment.Trim().ToUpperInvariant() switch
            {
                "US" => ServerEnvironment.Us,
                "EU" => ServerEnvironment.Eu,
                _ => throw new InvalidOperationException("Maxio:Environment must be US or EU (or blank for US).")
            };
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        var failures = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) failures.Add("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(o.Subdomain)) failures.Add("Maxio:Subdomain is not configured.");
        if (!string.IsNullOrWhiteSpace(o.Environment) &&
            !o.Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase) &&
            !o.Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase))
            failures.Add("Maxio:Environment must be US or EU (or blank for US).");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) &&
            !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            failures.Add("Maxio:BaseUrl must be an absolute http(s) URL when set.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SECTION);
        services.Configure<MaxioSettings>(section);
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>().ValidateOnStart();

        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        // Fail fast: the host refuses to start when the settings are unusable.
        var validation = new MaxioSettingsValidator().Validate(null, settings);
        if (validation.Failed)
            throw new InvalidOperationException(string.Join(" ", validation.Failures!));

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = settings.ServerEnvironment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt
            options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };
            if (settings.ServerEnvironment == ServerEnvironment.Eu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
