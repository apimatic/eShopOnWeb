using System;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = new MaxioSettings();
        var section = configuration.GetSection(SectionName);
        s.ApiKey = section["ApiKey"];
        s.Subdomain = section["Subdomain"];
        s.Environment = section["Environment"];
        s.BaseUrl = section["BaseUrl"];

        var missing = new[]
        {
            (nameof(ApiKey), s.ApiKey), (nameof(Subdomain), s.Subdomain), (nameof(Environment), s.Environment)
        }.Where(x => string.IsNullOrWhiteSpace(x.Item2)).Select(x => $"{SectionName}:{x.Item1}").ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException("Missing Maxio configuration: " + string.Join(", ", missing));
        }

        if (!string.Equals(s.Environment, "US", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(s.Environment, "EU", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{SectionName}:Environment must be US or EU.");
        }

        if (!string.IsNullOrWhiteSpace(s.BaseUrl) &&
            !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
        {
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute http(s) URL when set.");
        }

        return s;
    }
}
