using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A failure the endpoint answers with <see cref="Status"/> and <see cref="Reason"/>.</summary>
public class MaxioException : Exception
{
    public int Status { get; }
    public string Reason { get; }
    public MaxioException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
        Reason = reason;
    }
}
