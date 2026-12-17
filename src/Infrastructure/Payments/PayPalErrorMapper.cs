using System.Net;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

internal static class PayPalErrorMapper
{
    public static PaymentOperationException Map(PayPalApiException exception, string action)
    {
        var statusCode = exception.StatusCode switch
        {
            HttpStatusCode.BadRequest => 422,
            HttpStatusCode.UnprocessableEntity => 422,
            HttpStatusCode.NotFound => 404,
            HttpStatusCode.Conflict => 409,
            HttpStatusCode.Forbidden => 502,
            HttpStatusCode.Unauthorized => 502,
            _ => 502
        };

        return new PaymentOperationException(
            statusCode,
            $"PayPal {action} failed: {exception.SafeSummary()}",
            exception.ErrorName ?? "PAYPAL_ERROR");
    }
}
