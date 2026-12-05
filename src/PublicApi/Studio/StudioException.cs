using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out; carries the HTTP status and a reason for the caller.</summary>
public class StudioException : Exception
{
    public StudioException(int statusCode, string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }

    /// <summary>The provider may have acted although no usable answer came back (write outcome unknown).</summary>
    public bool OutcomeUnknown { get; init; }

    /// <summary>Keep the booking claim: the outcome could not be settled, a later request settles it.</summary>
    public bool KeepClaim { get; init; }
}
