using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public sealed class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Refuses to start the host when a required key is missing or blank (a blank part is not a present one).</summary>
    public static void Validate(IConfiguration configuration)
    {
        foreach (var key in new[] { "ApiKey", "SiteId", "Username", "Password" })
        {
            if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:{key}"]))
                throw new InvalidOperationException($"{SectionName}:{key} is not configured. Set it with user-secrets or your secret store before starting the app.");
        }
        var baseUrl = configuration[$"{SectionName}:BaseUrl"];
        if (!string.IsNullOrWhiteSpace(baseUrl) && !Uri.TryCreate(baseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException($"{SectionName}:BaseUrl is set but is not an absolute URL.");
    }
}

/// <summary>A refusal the endpoint can name: carries the status and the reason shown to the caller.</summary>
public sealed class StudioException : Exception
{
    public StudioException(int status, string reason, Exception? inner = null, bool outcomeUnknown = false) : base(reason, inner)
    {
        Status = status;
        Reason = reason;
        OutcomeUnknown = outcomeUnknown;
    }

    public int Status { get; }
    public string Reason { get; }
    /// <summary>A write whose connection failed: the provider may already have acted.</summary>
    public bool OutcomeUnknown { get; }
}
