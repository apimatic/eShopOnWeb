using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A Maxio Advanced Billing failure translated into an application-level, caller-safe error.
/// The service boundary converts every SDK failure kind (provider 4xx/5xx with typed or raw
/// bodies, unreadable bodies, transport failures, credential faults) into this type, so the
/// HTTP boundary has a single failure type to map. Messages never carry SDK internals or
/// secrets; the provider's own error detail (status + payload) is summarized, not echoed raw.
/// </summary>
public class MaxioSubscriptionException : Exception
{
    public MaxioSubscriptionException(string message) : base(message)
    {
    }

    public MaxioSubscriptionException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public MaxioSubscriptionException(string message, int? statusCode, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    /// <summary>
    /// The provider's HTTP status when the failure came from an answered call; null for
    /// transport faults, credential faults and unsettled unknown outcomes. The HTTP boundary
    /// maps caller-actionable statuses (4xx) through and everything else to 5xx.
    /// </summary>
    public int? StatusCode { get; }
}