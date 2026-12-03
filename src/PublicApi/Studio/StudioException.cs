using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public enum StudioFailure
{
    /// <summary>The request cannot be carried out (4xx with a reason).</summary>
    Rejected,
    /// <summary>The studio system or our credentials for it are unavailable; nothing was done.</summary>
    Unavailable,
    /// <summary>A write may or may not have been applied by the studio system.</summary>
    Unknown,
}

public class StudioException : Exception
{
    public StudioException(int status, string reason, StudioFailure failure = StudioFailure.Rejected, Exception? inner = null)
        : base(reason, inner)
    {
        Status = status;
        Failure = failure;
    }

    public int Status { get; }
    public StudioFailure Failure { get; }
}
