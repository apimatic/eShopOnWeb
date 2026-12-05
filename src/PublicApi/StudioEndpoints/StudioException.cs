using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out a request; carries the HTTP status and a reason for the caller.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public string Code { get; }

    /// <summary>True when a write may still have reached the studio (connection failed after sending).</summary>
    public bool OutcomeUnknown { get; }

    public StudioException(int status, string code, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
        OutcomeUnknown = outcomeUnknown;
    }
}
