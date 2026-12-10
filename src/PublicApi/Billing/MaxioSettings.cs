using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The <c>Maxio:</c> configuration section. Values come from configuration (user-secrets, environment, ...), never from code.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set, used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var settings = new MaxioSettings
        {
            ApiKey = section["ApiKey"],
            Subdomain = section["Subdomain"],
            Environment = section["Environment"],
            BaseUrl = section["BaseUrl"],
        };
        settings.Validate();
        return settings;
    }

    /// <summary>Fails fast (naming the key, never the value) so the host refuses to start with a bad setup.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured.");
        if (!TryGetEnvironment(out _))
            throw new InvalidOperationException("Maxio:Environment must be 'Us' or 'Eu'.");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL when set.");
    }

    private bool TryGetEnvironment(out bool isEu)
    {
        isEu = false;
        if (string.Equals(Environment?.Trim(), "us", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(Environment?.Trim(), "eu", StringComparison.OrdinalIgnoreCase)) { isEu = true; return true; }
        return false;
    }

    public void Apply(MaxioAdvancedBillingClientOptions options)
    {
        TryGetEnvironment(out var isEu);
        options.BasicAuth = new BasicAuthCredentials { Username = ApiKey!.Trim(), Password = "x" };
        options.Environment = isEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
        options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the handler budget bounds the whole call
        options.Retry = new RetryOptions { MaxRetries = 2 };
        var hasBase = !string.IsNullOrWhiteSpace(BaseUrl);
        if (isEu)
        {
            options.Server.Production.Eu.Site = Subdomain!.Trim();
            if (hasBase) options.Server.Production.Eu.BaseUrl = BaseUrl!;
        }
        else
        {
            options.Server.Production.Us.Site = Subdomain!.Trim();
            if (hasBase) options.Server.Production.Us.BaseUrl = BaseUrl!;
        }
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = MaxioSettings.Load(configuration); // throws at startup when misconfigured
        services.AddMaxioAdvancedBillingClient(settings.Apply)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddScoped<BillingService>();
        return services;
    }
}
