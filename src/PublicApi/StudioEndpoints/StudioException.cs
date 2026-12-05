using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out a request: carries the HTTP status, a stable code and a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public StudioException(int statusCode, string code, string reason, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

/// <summary>A write whose connection failed after Mindbody may have acted.</summary>
public class StudioOutcomeUnknownException : StudioException
{
    public StudioOutcomeUnknownException(int statusCode, string code, string reason, Exception? inner = null)
        : base(statusCode, code, reason, inner) { }
}
