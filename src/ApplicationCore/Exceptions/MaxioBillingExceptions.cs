using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base type for failures raised by the subscription billing integration.
/// </summary>
public class MaxioBillingException : Exception
{
    public MaxioBillingException(string message) : base(message)
    {
    }

    public MaxioBillingException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>
/// The Maxio integration has not been configured (missing Maxio:* settings).
/// </summary>
public sealed class MaxioNotConfiguredException : MaxioBillingException
{
    public MaxioNotConfiguredException(string message) : base(message)
    {
    }
}

/// <summary>
/// The requested plan handle does not exist in the configured product family.
/// </summary>
public sealed class MaxioPlanNotFoundException : MaxioBillingException
{
    public MaxioPlanNotFoundException(string planHandle, IReadOnlyList<string> availablePlans)
        : base($"Plan '{planHandle}' was not found in the configured Maxio product family. " +
               $"Available plans: {(availablePlans.Count == 0 ? "(none)" : string.Join(", ", availablePlans))}.")
    {
        PlanHandle = planHandle;
        AvailablePlans = availablePlans;
    }

    public string PlanHandle { get; }
    public IReadOnlyList<string> AvailablePlans { get; }
}

/// <summary>
/// Maxio returned a non-success response.
/// </summary>
public sealed class MaxioApiException : MaxioBillingException
{
    public MaxioApiException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}