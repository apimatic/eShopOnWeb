using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The app cannot carry out a request. Carries the HTTP status and a reason for the caller;
/// translated to a JSON error body by <see cref="Middleware.ExceptionMiddleware"/>.
/// </summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string? Code { get; }

    public StudioException(int statusCode, string message, string? code = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}
