using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// A billing failure already translated to the HTTP outcome the caller should see.
/// The message is caller-safe (never an SDK/framework message).
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public int? RetryAfterSeconds { get; init; }

    public BillingException(int statusCode, string message, IReadOnlyList<string>? errors = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }
}
