using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure already translated into a caller-safe HTTP status and message.</summary>
public class SubscriptionException : Exception
{
    public int Status { get; }
    public SubscriptionException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}
