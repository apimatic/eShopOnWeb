using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the application cannot carry out: answered as <see cref="StatusCode"/> with a reason.</summary>
public class StudioException : Exception
{
    public StudioException(int statusCode, string reason, string code = "studio_request_refused", Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }
}

/// <summary>A write whose connection failed after the provider may have acted: the caller must settle it.</summary>
public sealed class StudioOutcomeUnknownException : StudioException
{
    public StudioOutcomeUnknownException(string reason, Exception inner)
        : base(503, reason, "studio_outcome_unknown", inner)
    {
    }
}
