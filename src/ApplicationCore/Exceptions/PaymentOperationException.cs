using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentOperationException : Exception
{
    public PaymentOperationException(string message, int statusCode = 400, string? code = null,
        bool requiresBrowserApproval = false, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
        RequiresBrowserApproval = requiresBrowserApproval;
    }

    public int StatusCode { get; }
    public string? Code { get; }
    public bool RequiresBrowserApproval { get; }
}
