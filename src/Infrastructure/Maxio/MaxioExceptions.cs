using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thrown when the Maxio integration is missing required configuration
/// (Maxio:ApiKey plus either Maxio:BaseUrl or Maxio:Subdomain).
/// </summary>
public class MaxioNotConfiguredException : Exception
{
    public MaxioNotConfiguredException()
        : base("The Maxio billing integration is not configured. Provide Maxio:ApiKey and either " +
               "Maxio:BaseUrl or Maxio:Subdomain (via appsettings.json, .NET user-secrets, or the " +
               "MAXIO_API_KEY / MAXIO_SITE_SUBDOMAIN environment variables).")
    {
    }

    public MaxioNotConfiguredException(string message) : base(message)
    {
    }
}

/// <summary>
/// Thrown when the Maxio API responds with a non-success status.
/// <see cref="Errors"/> carries the spec's error model
/// (<c>{ "errors": [...] }</c>) when it could be parsed from the response body.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, IReadOnlyList<string> errors, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    /// <summary>HTTP status code returned by the Maxio API.</summary>
    public int StatusCode { get; }

    /// <summary>Error messages from the Maxio response body, when parseable.</summary>
    public IReadOnlyList<string> Errors { get; }
}