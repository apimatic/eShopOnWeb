using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>Maxio settings required by the subscription feature are missing.</summary>
public sealed class MaxioConfigurationException : Exception
{
    public MaxioConfigurationException(string message) : base(message)
    {
    }
}

/// <summary>A plan handle does not identify a plan in the configured product family,
/// or the plan cannot be subscribed to through this API.</summary>
public sealed class MaxioPlanException : Exception
{
    public MaxioPlanException(string message) : base(message)
    {
    }
}

/// <summary>A non-successful response from Maxio Advanced Billing.</summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}
