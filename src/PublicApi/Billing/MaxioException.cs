using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioException(
    int statusCode, string message, HttpStatusCode? providerStatus = null) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public HttpStatusCode? ProviderStatus { get; } = providerStatus;

    public static MaxioException Configuration() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is not configured.");

    public static MaxioException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "Maxio returned an invalid billing response.");
}
