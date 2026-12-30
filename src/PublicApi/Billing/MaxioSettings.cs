using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings read from the "Maxio:" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or configuration.");
        if (string.IsNullOrWhiteSpace(s.BaseUrl) && string.IsNullOrWhiteSpace(s.Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");
        if (!string.IsNullOrWhiteSpace(s.Environment) && !Enum.TryParse<MaxioAdvancedBilling.Servers.ServerEnvironment>(s.Environment, true, out _))
            throw new InvalidOperationException("Maxio:Environment must be 'Us' or 'Eu'.");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL.");
        return s;
    }

    public MaxioAdvancedBilling.Servers.ServerEnvironment ServerEnvironment =>
        string.IsNullOrWhiteSpace(Environment)
            ? MaxioAdvancedBilling.Servers.ServerEnvironment.Us
            : Enum.Parse<MaxioAdvancedBilling.Servers.ServerEnvironment>(Environment, true);
}
