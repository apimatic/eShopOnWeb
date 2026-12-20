using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>A non-success response from the Maxio Advanced Billing API.</summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode, IReadOnlyList<string> errors, string path)
        : base($"Maxio API call to '{path}' failed with {(int)statusCode} ({statusCode}): {string.Join(" | ", errors)}")
    {
        StatusCode = statusCode;
        Errors = errors;
        Path = path;
    }

    public HttpStatusCode StatusCode { get; }
    public IReadOnlyList<string> Errors { get; }
    public string Path { get; }
}

/// <summary>The Maxio settings required for subscription billing are absent.</summary>
public sealed class MaxioNotConfiguredException : Exception
{
    public MaxioNotConfiguredException(IReadOnlyList<string> missingSettings)
        : base($"Subscription billing is not configured. Missing: {string.Join(", ", missingSettings)}")
    {
        MissingSettings = missingSettings;
    }

    public IReadOnlyList<string> MissingSettings { get; }
}
