using System;
using System.Net;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public class PaymentOperationException : Exception
{
    public PaymentOperationException(int statusCode, string message, string? code = null) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string? Code { get; }
}

public class PayPalApiException : Exception
{
    public PayPalApiException(HttpStatusCode statusCode, string errorName, string message, string? issue = null, string? description = null, string? debugId = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorName = errorName;
        Issue = issue;
        Description = description;
        DebugId = debugId;
    }

    public HttpStatusCode StatusCode { get; }
    public string ErrorName { get; }
    public string? Issue { get; }
    public string? Description { get; }
    public string? DebugId { get; }
}

public class PayPalConfigurationException : Exception
{
    public PayPalConfigurationException(string message) : base(message)
    {
    }
}
