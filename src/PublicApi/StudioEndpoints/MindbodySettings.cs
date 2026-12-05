using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override; used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    public static MindbodySettings Read(IConfiguration configuration)
    {
        var settings = new MindbodySettings();
        configuration.GetSection(SECTION).Bind(settings);
        return settings;
    }

    public int SiteIdNumber => int.Parse(SiteId!, CultureInfo.InvariantCulture);

    /// <summary>Refuses to start when a credential is missing or blank (every part is checked).</summary>
    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
            throw new InvalidOperationException("Missing Mindbody settings: " + string.Join(", ", missing));
        if (!int.TryParse(SiteId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            throw new InvalidOperationException("Mindbody:SiteId must be a number.");
    }
}

/// <summary>A refusal the endpoint answers with a 4xx/5xx status and a reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public StudioException(int status, string reason, Exception? inner = null) : base(reason, inner) => Status = status;
}

/// <summary>A write whose outcome is not known (connection lost / timed out / unreadable 2xx).</summary>
public class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(Exception inner) : base("unknown outcome", inner) { }
}
