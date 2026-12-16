using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class PaymentOperationException : Exception
{
    public PaymentOperationException(int statusCode, string errorCode, string message) : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    public int StatusCode { get; }
    public string ErrorCode { get; }
}

public class PaymentValidationException : PaymentOperationException
{
    public PaymentValidationException(string message) : base(400, "VALIDATION_ERROR", message)
    {
    }
}

public class PaymentNotFoundException : PaymentOperationException
{
    public PaymentNotFoundException(string message, string errorCode = "NOT_FOUND") : base(404, errorCode, message)
    {
    }
}

public class PaymentConflictException : PaymentOperationException
{
    public PaymentConflictException(string errorCode, string message) : base(409, errorCode, message)
    {
    }
}
