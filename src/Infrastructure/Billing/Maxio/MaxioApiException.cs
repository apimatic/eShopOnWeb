using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>A Maxio call that did not produce a usable success response.</summary>
internal class MaxioApiException : Exception
{
    public MaxioApiException(string operation, HttpStatusCode? statusCode, IReadOnlyList<string> errors, Exception? innerException = null)
        : base($"Maxio {operation} failed ({(statusCode is null ? "no usable response" : (int)statusCode)}): {string.Join("; ", errors)}", innerException)
    {
        StatusCode = statusCode;
        Errors = errors;
    }

    /// <summary>Null when no usable response was received (timeout, connection failure, unreadable body).</summary>
    public HttpStatusCode? StatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>Maxio understood the request and refused it.</summary>
    public bool IsRejection => StatusCode == HttpStatusCode.UnprocessableEntity;

    /// <summary>The failure says nothing about the request itself, so the same request may succeed later.</summary>
    public bool IsTransient => StatusCode is null or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError;

    /// <summary>
    /// For a create: the resource may exist regardless of this failure, because the response was lost, because an
    /// identical request won a race, or because its reference/uniqueness token is already taken.
    /// </summary>
    public bool MayAlreadyExist => IsTransient || IsRejection || StatusCode == HttpStatusCode.Conflict;
}
