using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>A failure already translated to a caller-safe status and message.</summary>
public class SubscriptionException : Exception
{
    public int Status { get; }

    public SubscriptionException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}
