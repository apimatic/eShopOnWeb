using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// An error returned by (or while talking to) the external billing provider.
/// StatusCode is the HTTP status that the API layer should surface to the caller.
/// </summary>
public class BillingProviderException : Exception
{
    public int StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public BillingProviderException(int statusCode, string message, IEnumerable<string>? errors = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Errors = errors?.Where(e => !string.IsNullOrWhiteSpace(e)).ToArray() ?? Array.Empty<string>();
    }
}
