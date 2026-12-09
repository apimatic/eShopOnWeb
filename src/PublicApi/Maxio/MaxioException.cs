using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The app cannot carry out a request; carries the HTTP status and a caller-safe reason.</summary>
public class MaxioException : Exception
{
    public int Status { get; }

    public MaxioException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
    }
}
