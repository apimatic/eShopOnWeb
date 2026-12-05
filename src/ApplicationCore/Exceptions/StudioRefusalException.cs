using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>The studio feature cannot carry out a request; carries the status, a stable code and a reason for the caller.</summary>
public class StudioRefusalException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public Guid? BookingId { get; init; }

    public StudioRefusalException(int statusCode, string code, string reason, Exception? inner = null)
        : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}
