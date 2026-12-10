using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out a request: carries the 4xx/5xx status and a caller-safe reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }

    public StudioException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
    }
}
