using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A request the app cannot carry out: answered with <see cref="Status"/> and a reason.</summary>
public sealed class BillingException : Exception
{
    public int Status { get; }

    /// <summary>True when the connection dropped or timed out: a write's outcome is unknown.</summary>
    public bool Dropped { get; }

    public BillingException(int status, string reason, bool dropped = false, Exception? inner = null)
        : base(reason, inner)
    {
        Status = status;
        Dropped = dropped;
    }
}
