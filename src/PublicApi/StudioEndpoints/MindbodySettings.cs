using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MindbodySettings s) =>
        !string.IsNullOrWhiteSpace(s.ApiKey) && !string.IsNullOrWhiteSpace(s.SiteId) &&
        !string.IsNullOrWhiteSpace(s.Username) && !string.IsNullOrWhiteSpace(s.Password);
}

/// <summary>
/// A request the studio endpoints cannot carry out. The exception middleware answers with
/// <see cref="StatusCode"/> and <see cref="Exception.Message"/> as the reason.
/// </summary>
public class StudioException : Exception
{
    public StudioException(int statusCode, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }

    /// <summary>True when a write may still have landed at Mindbody (timeout, dropped connection, unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }

    public static StudioException BadRequest(string message) => new(400, message);
    public static StudioException NotFound(string message) => new(404, message);
    public static StudioException Conflict(string message) => new(409, message);
}
