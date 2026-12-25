using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public enum MaxioFailure
{
    NotConfigured,
    Unavailable,
    Timeout,
    InvalidResponse,
    Conflict,
    Rejected
}

public sealed class MaxioException : Exception
{
    public MaxioException(MaxioFailure failure) : base("The Maxio billing operation failed.")
    {
        Failure = failure;
    }

    public MaxioFailure Failure { get; }
}
