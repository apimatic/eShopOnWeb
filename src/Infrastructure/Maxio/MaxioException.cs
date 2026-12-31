using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public enum MaxioFailure { InvalidResponse, Unavailable, Timeout, Rejected, Conflict, NotFound }

public sealed class MaxioException : Exception
{
    public MaxioFailure Failure { get; }

    internal MaxioException(MaxioFailure failure) : base($"Billing request failed ({failure}).")
    {
        Failure = failure;
    }
}
