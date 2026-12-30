using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioException : Exception
{
    private MaxioException(string operation, int statusCode, string message, HttpStatusCode? providerStatus = null)
        : base(message)
    {
        Operation = operation;
        StatusCode = statusCode;
        ProviderStatus = providerStatus;
    }

    public string Operation { get; }
    public int StatusCode { get; }
    public HttpStatusCode? ProviderStatus { get; }

    public static MaxioException Configuration() =>
        new("configure", StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");

    public static MaxioException Unavailable(string operation, HttpStatusCode? status = null) =>
        new(operation, StatusCodes.Status503ServiceUnavailable, "Subscription billing is temporarily unavailable.", status);

    public static MaxioException InvalidResponse(string operation, HttpStatusCode? status = null) =>
        new(operation, StatusCodes.Status502BadGateway, "Subscription billing returned an unexpected response.", status);

    public static MaxioException Rejected(string operation, HttpStatusCode status) =>
        new(operation, StatusCodes.Status422UnprocessableEntity, "Subscription billing could not complete enrollment.", status);
}
