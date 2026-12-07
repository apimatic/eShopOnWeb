using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Refuses to start the host when a credential is missing or blank (names the key, never the value).</summary>
public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(options.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(options.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(options.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(options.Password)) missing.Add("Mindbody:Password");
        return missing.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Mindbody settings are not configured: " + string.Join(", ", missing) +
                ". Set them with user-secrets, environment variables or another configuration source.");
    }
}

/// <summary>A refusal the studio endpoints answer with a 4xx/5xx status and a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public int? RetryAfterSeconds { get; }

    public StudioException(int statusCode, string message, int? retryAfterSeconds = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        RetryAfterSeconds = retryAfterSeconds;
    }

    public static StudioException BadRequest(string message) => new(400, message);
    public static StudioException NotFound(string message) => new(404, message);
    public static StudioException Conflict(string message) => new(409, message);
    public static StudioException Unavailable(string message, Exception? inner = null) => new(503, message, 5, inner);
}

/// <summary>A write whose connection failed after the provider may have acted.</summary>
public class MindbodyOutcomeUnknownException : Exception
{
    public MindbodyOutcomeUnknownException(Exception inner) : base("The studio did not confirm the request.", inner) { }
}
