using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public static BillingException ConfigurationError() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable due to its configuration.");

    public static BillingException InvalidMaxioResponse() =>
        new(StatusCodes.Status502BadGateway, "Maxio returned an unexpected billing response.");
}
