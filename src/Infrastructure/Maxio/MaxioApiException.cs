using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Thrown when the Maxio Billing API returns a non-success HTTP status.
/// </summary>
public class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string message, IReadOnlyList<string>? errors = null)
        : base(message)
    {
        StatusCode = statusCode;
        Errors = errors ?? Array.Empty<string>();
    }

    /// <summary>HTTP status code returned by the Maxio API.</summary>
    public int StatusCode { get; }

    /// <summary>Error messages parsed from the Maxio error payload, when available.</summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>True when Maxio rejected the request as a duplicate submission (409).</summary>
    public bool IsDuplicateSubmission => StatusCode == 409;
}

/// <summary>
/// Thrown when the requested plan (product) cannot be resolved in the configured product family.
/// </summary>
public class MaxioProductNotFoundException : Exception
{
    public MaxioProductNotFoundException(string productHandle, IEnumerable<string> availableHandles)
        : base($"Product '{productHandle}' was not found in the configured Maxio product family. " +
               $"Available products: {string.Join(", ", availableHandles)}.")
    {
        AvailableHandles = availableHandles;
    }

    public IEnumerable<string> AvailableHandles { get; }
}