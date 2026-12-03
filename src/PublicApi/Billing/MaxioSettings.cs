using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The <c>Maxio:</c> configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout of one Maxio call.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Total budget of one request, covering every Maxio call and any wait on a claim.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(60);

    /// <summary>Throws when a required part of the Maxio configuration is missing, so the host refuses to start.</summary>
    public MaxioSettings Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured. Set it with user-secrets or your secret store.");
        ResolveEnvironment();
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");
        return this;
    }

    public ServerEnvironment ResolveEnvironment()
    {
        var value = Environment!.Trim();
        if (string.Equals(value, ServerEnvironment.Us.Value, StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (string.Equals(value, ServerEnvironment.Eu.Value, StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;
        throw new InvalidOperationException("Maxio:Environment must be US or EU.");
    }

    public void Apply(MaxioAdvancedBillingClientOptions options)
    {
        var environment = ResolveEnvironment();
        options.Environment = environment;
        options.Timeout = AttemptTimeout;
        options.BasicAuth = new BasicAuthCredentials { Username = ApiKey!, Password = "x" };
        if (environment == ServerEnvironment.Us)
        {
            options.Server.Production.Us.Site = Subdomain!;
            if (!string.IsNullOrWhiteSpace(BaseUrl)) options.Server.Production.Us.BaseUrl = BaseUrl;
        }
        else
        {
            options.Server.Production.Eu.Site = Subdomain!;
            if (!string.IsNullOrWhiteSpace(BaseUrl)) options.Server.Production.Eu.BaseUrl = BaseUrl;
        }
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = (configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings()).Validate();

        services.AddMaxioAdvancedBillingClient(options => settings.Apply(options))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<MaxioClaimService>();
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
