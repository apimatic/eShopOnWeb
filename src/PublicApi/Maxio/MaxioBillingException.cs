using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The single failure type the subscription services raise after translating every
/// Maxio SDK exception kind (typed API errors, raw API errors, connection failures,
/// timeouts, credential failures, unreadable bodies) into one caller-facing status.
/// <see cref="Message"/> is always caller-safe: provider error bodies stay in the
/// server logs. <see cref="StatusCode"/> is the HTTP status
/// <c>ExceptionMiddleware</c> should surface; <c>null</c> means 500.
/// </summary>
public class MaxioBillingException : Exception
{
    public MaxioBillingException(int? statusCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public int? StatusCode { get; }
}