using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentOperationException : Exception
{
    public PaymentOperationException(string message, int statusCode = 400, string? code = null) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string? Code { get; }
}

public class PayPalApiException : Exception
{
    public PayPalApiException(string message, int? httpStatusCode = null, string? errorName = null,
        string? issue = null, string? debugId = null) : base(message)
    {
        HttpStatusCode = httpStatusCode;
        ErrorName = errorName;
        Issue = issue;
        DebugId = debugId;
    }

    public int? HttpStatusCode { get; }
    public string? ErrorName { get; }
    public string? Issue { get; }
    public string? DebugId { get; }
    public bool RequiresPayerAction { get; init; }
}
