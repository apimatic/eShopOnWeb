using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The <c>Maxio:</c> configuration section. No value is hard-coded anywhere.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override; used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    private bool IsUs => string.Equals(Environment?.Trim(), "US", StringComparison.OrdinalIgnoreCase);
    private bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    /// <summary>Throws (naming the key, never the value) when the settings cannot be used.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (US or EU).");
        if (!IsUs && !IsEu)
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL when set.");
    }

    public void Apply(MaxioAdvancedBillingClientOptions options)
    {
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? null : BaseUrl.Trim();
        options.BasicAuth = new BasicAuthCredentials { Username = ApiKey!.Trim(), Password = "x" };
        if (IsEu)
        {
            options.Environment = ServerEnvironment.Eu;
            options.Server.Production.Eu.Site = Subdomain!.Trim();
            if (baseUrl != null) options.Server.Production.Eu.BaseUrl = baseUrl;
        }
        else
        {
            options.Environment = ServerEnvironment.Us;
            options.Server.Production.Us.Site = Subdomain!.Trim();
            if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
        }
    }
}

public static class MaxioServiceExtensions
{
    /// <summary>
    /// Binds and validates the Maxio settings (the host refuses to start when they are unusable) and
    /// registers the SDK client. The client is a singleton: its options are built once, so a rotated key
    /// takes effect on restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            settings.Apply(options);
            options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole call is bounded in MaxioGateway
            // The app owns write retries: the SDK may only resend reads.
            options.Retry = new RetryOptions { IdempotentMethods = [HttpMethod.Get, HttpMethod.Head, HttpMethod.Options] };
            options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddScoped<MaxioGateway>();
        services.AddSingleton<OperationClaims>();
        services.AddScoped<BillingService>();
        return services;
    }
}
