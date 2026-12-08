using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Maxio settings, read from the "Maxio:" configuration section (values come from user-secrets or any other provider).</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public bool Eu => string.Equals(Environment?.Trim(), "Eu", StringComparison.OrdinalIgnoreCase);

    /// <summary>Fails fast, naming the missing KEY (never a value).</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        if (!string.IsNullOrWhiteSpace(Environment) &&
            !string.Equals(Environment.Trim(), "Us", StringComparison.OrdinalIgnoreCase) && !Eu)
            throw new InvalidOperationException("Maxio:Environment must be 'Us' or 'Eu'.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL when set.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // host refuses to start on a missing / blank part

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15);   // per attempt
                options.Retry = new RetryOptions { MaxRetries = 2 };
                options.Environment = settings.Eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // used verbatim as the API base address
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
                }
                else if (settings.Eu)
                {
                    options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                }
                options.Logging = new LoggingOptions { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });
        services.AddScoped<BillingService>();
        return services;
    }
}
