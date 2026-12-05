using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the app cannot carry out; answered with <see cref="StatusCode"/> and <see cref="Reason"/>.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string Reason { get; }
    public string? Code { get; }

    public StudioException(int statusCode, string reason, string? code = null, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Reason = reason;
        Code = code;
    }
}

/// <summary>A write whose outcome could not be settled; its claim stays Pending so the lease takeover re-reads it.</summary>
public class UnknownOutcomeException : StudioException
{
    public UnknownOutcomeException(string reason, Exception? inner = null)
        : base(504, reason, "outcome_unknown", inner) { }
}
