using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A billing request the app cannot carry out; carries the HTTP status and a caller-safe reason.</summary>
public class MaxioBillingException : Exception
{
    public HttpStatusCode Status { get; }

    public MaxioBillingException(HttpStatusCode status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }

    public static MaxioBillingException BadRequest(string message) => new(HttpStatusCode.BadRequest, message);
    public static MaxioBillingException NotFound(string message) => new(HttpStatusCode.NotFound, message);
    public static MaxioBillingException Conflict(string message) => new(HttpStatusCode.Conflict, message);
}
