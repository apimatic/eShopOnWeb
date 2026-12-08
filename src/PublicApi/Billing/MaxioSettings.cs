using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The "Maxio:" configuration section. Values come from configuration only (user-secrets in development).
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout of one SDK call.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Deadline for everything one HTTP request does against Maxio.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);

    /// <summary>
    /// Reads and validates the section; throws (so the host refuses to start) when something is missing.
    /// </summary>
    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        var hasBaseUrl = !string.IsNullOrWhiteSpace(s.BaseUrl);
        if (!hasBaseUrl && string.IsNullOrWhiteSpace(s.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).");
        if (hasBaseUrl && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");
        if (!string.IsNullOrWhiteSpace(s.Environment) &&
            !s.Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase) &&
            !s.Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        return s;
    }

    public bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    public void Apply(MaxioAdvancedBillingClientOptions options)
    {
        options.Environment = IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
        options.Timeout = AttemptTimeout;
        options.BasicAuth = new BasicAuthCredentials { Username = ApiKey!, Password = "x" };
        var overrideUrl = !string.IsNullOrWhiteSpace(BaseUrl);
        if (IsEu)
        {
            if (overrideUrl) options.Server.Production.Eu.BaseUrl = BaseUrl!;
            else options.Server.Production.Eu.Site = Subdomain!.Trim();
        }
        else
        {
            if (overrideUrl) options.Server.Production.Us.BaseUrl = BaseUrl!;
            else options.Server.Production.Us.Site = Subdomain!.Trim();
        }
    }
}
