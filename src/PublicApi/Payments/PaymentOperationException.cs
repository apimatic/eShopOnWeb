using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PaymentOperationException : Exception
{
    public PaymentOperationException(int statusCode, string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }
    public string Code { get; }

    public static PaymentOperationException BadRequest(string message, string code = "BAD_REQUEST") =>
        new((int)HttpStatusCode.BadRequest, code, message);

    public static PaymentOperationException NotFound(string message, string code = "NOT_FOUND") =>
        new((int)HttpStatusCode.NotFound, code, message);

    public static PaymentOperationException Conflict(string message, string code = "CONFLICT") =>
        new((int)HttpStatusCode.Conflict, code, message);

    public static PaymentOperationException Unprocessable(string message, string code = "UNPROCESSABLE") =>
        new((int)HttpStatusCode.UnprocessableEntity, code, message);
}
