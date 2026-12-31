using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingException(int statusCode, string message, HttpStatusCode? maxioStatus = null)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public HttpStatusCode? MaxioStatus { get; } = maxioStatus;

    public bool CanReconcileWrite => MaxioStatus is HttpStatusCode.UnprocessableEntity or HttpStatusCode.RequestTimeout
        || ((StatusCode is StatusCodes.Status502BadGateway or StatusCodes.Status504GatewayTimeout)
            && (MaxioStatus is null || (int)MaxioStatus >= 500));

    public static BillingException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned an unexpected response.");
}
