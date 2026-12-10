using System;
using System.Net;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>
/// Caller-facing failure raised by the payment boundary. The message is safe to return
/// to an API caller; provider internals stay in the logs.
/// </summary>
public class PaymentException : Exception
{
    public PaymentException(HttpStatusCode statusCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}

public sealed class PaymentValidationException : PaymentException
{
    public PaymentValidationException(string message) : base(HttpStatusCode.BadRequest, message)
    {
    }
}

public sealed class PaymentNotFoundException : PaymentException
{
    public PaymentNotFoundException(string message) : base(HttpStatusCode.NotFound, message)
    {
    }
}

public sealed class PaymentConflictException : PaymentException
{
    public PaymentConflictException(string message) : base(HttpStatusCode.Conflict, message)
    {
    }
}

public sealed class PaymentProviderException : PaymentException
{
    public PaymentProviderException(HttpStatusCode statusCode, string message, Exception? innerException = null)
        : base(statusCode, message, innerException)
    {
    }
}
