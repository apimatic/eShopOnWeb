using System;
using System.Linq;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// The "Maxio:" configuration section. Values come from configuration only (user-secrets locally).
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        var missing = new[]
        {
            (nameof(ApiKey), s.ApiKey), (nameof(Subdomain), s.Subdomain), (nameof(Environment), s.Environment)
        }.Where(x => string.IsNullOrWhiteSpace(x.Item2)).Select(x => $"{SectionName}:{x.Item1}").ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"Maxio settings are not configured: {string.Join(", ", missing)}. Set them with user-secrets or the environment.");
        if (!Enum.TryParse<EnvironmentKind>(s.Environment, true, out _))
            throw new InvalidOperationException($"{SectionName}:Environment must be 'Us' or 'Eu'.");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) &&
            !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute http(s) URL.");
        return s;
    }

    private enum EnvironmentKind { Us, Eu }

    public static IServiceCollection AddMaxioBilling(IServiceCollection services, IConfiguration configuration)
    {
        var s = Load(configuration); // fail fast at startup: a missing/blank key stops the host
        var eu = string.Equals(s.Environment, "Eu", StringComparison.OrdinalIgnoreCase);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
            options.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole call is bounded in BillingService
            if (eu)
            {
                options.Server.Production.Eu.Site = s.Subdomain!;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl)) options.Server.Production.Eu.BaseUrl = s.BaseUrl!;
            }
            else
            {
                options.Server.Production.Us.Site = s.Subdomain!;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl)) options.Server.Production.Us.BaseUrl = s.BaseUrl!;
            }
        });
        services.AddSingleton<Converge>();
        services.AddScoped<BillingService>();
        return services;
    }
}
