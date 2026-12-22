using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// A non-success response from the Maxio API.
/// </summary>
/// <remarks>
/// Carries the status code and the decoded error list so callers can distinguish "the billing
/// system rejected this because it already exists" from "the billing system is unavailable".
/// </remarks>
internal sealed class MaxioApiException : BillingException
{
    public MaxioApiException(int statusCode, string message, IReadOnlyList<string> errors)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }
}