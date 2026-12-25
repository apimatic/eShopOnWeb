using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class BillingException : Exception
{
    public BillingException(int statusCode, string message) : base(message) => StatusCode = statusCode;

    public int StatusCode { get; }

    public static BillingException Unavailable() => new(StatusCodes.Status503ServiceUnavailable,
        "Billing is temporarily unavailable.");

    public static BillingException InvalidResponse() => new(StatusCodes.Status502BadGateway,
        "Billing returned an unexpected response.");

    public static BillingException Pending() => new(StatusCodes.Status503ServiceUnavailable,
        "Enrollment could not yet be confirmed. Check my-subscriptions or retry this same plan to reconcile it.");
}
