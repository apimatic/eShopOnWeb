using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one failure type the subscription service throws. <see cref="Status"/> is the HTTP status
/// this API answers with; the message is caller-safe.
/// </summary>
public sealed class MaxioException : Exception
{
    public int Status { get; }

    public MaxioException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}
