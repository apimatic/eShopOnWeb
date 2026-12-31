using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public enum MaxioFailure
{
    Unavailable,
    Rejected,
    InvalidResponse,
    Timeout
}

public sealed class MaxioException : Exception
{
    public MaxioFailure Failure { get; }

    public MaxioException(MaxioFailure failure) : base($"Maxio billing failure ({failure}).")
    {
        Failure = failure;
    }
}
