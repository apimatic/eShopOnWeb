using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the app cannot carry out; carries the HTTP status and a caller-safe reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    /// <summary>The call may have reached Mindbody (no usable answer, or a server error) and may have taken effect.</summary>
    public bool MayHaveLanded { get; set; }

    public StudioException(int statusCode, string code, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

/// <summary>A write whose outcome could not be settled: its claim stays pending for the recovery path.</summary>
public class UnknownOutcomeException : StudioException
{
    public UnknownOutcomeException(string reason, Exception? inner = null)
        : base(503, "outcome_unknown", reason, inner) { }
}
