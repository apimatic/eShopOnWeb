using System;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalException : Exception
{
    public PayPalException(int statusCode, string? issue, string message, string? debugId = null, string? rawBody = null)
        : base(message)
    {
        StatusCode = statusCode;
        Issue = issue;
        DebugId = debugId;
        RawBody = rawBody;
    }

    public int StatusCode { get; }
    public string? Issue { get; }
    public string? DebugId { get; }
    public string? RawBody { get; }
}
