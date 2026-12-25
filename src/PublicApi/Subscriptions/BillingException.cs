using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class BillingException(int statusCode, string title) : Exception(title)
{
    public int StatusCode { get; } = statusCode;

    public static BillingException InvalidResponse() => new(StatusCodes.Status502BadGateway,
        "Maxio returned an unexpected response.");

    public static BillingException Unavailable() => new(StatusCodes.Status503ServiceUnavailable,
        "Maxio billing is temporarily unavailable. Retry with the same plan.");

    public static BillingException Rejected() => new(StatusCodes.Status422UnprocessableEntity,
        "Maxio rejected the billing request. Check your billing details or contact support.");
}
