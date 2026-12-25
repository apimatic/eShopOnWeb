using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

internal sealed class MaxioException(string message, int statusCode, HttpStatusCode? providerStatus = null)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public HttpStatusCode? ProviderStatus { get; } = providerStatus;

    public static MaxioException Configuration() =>
        new("Subscription billing is not configured correctly.", StatusCodes.Status503ServiceUnavailable);

    public static MaxioException Unavailable() =>
        new("Subscription billing is temporarily unavailable. Please try again later.", StatusCodes.Status503ServiceUnavailable);

    public static MaxioException InvalidResponse() =>
        new("The billing provider returned an unexpected response.", StatusCodes.Status502BadGateway);

    public static MaxioException FromStatus(HttpStatusCode status) => status is HttpStatusCode.TooManyRequests || (int)status >= 500
        ? new(Unavailable().Message, StatusCodes.Status503ServiceUnavailable, status)
        : new("The billing provider could not complete the request.", StatusCodes.Status502BadGateway, status);
}
