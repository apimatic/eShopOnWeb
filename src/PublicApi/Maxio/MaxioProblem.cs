using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The app cannot carry out the request: answered to the caller as the given 4xx/5xx status with a reason.</summary>
public sealed class MaxioProblem : Exception
{
    public int Status { get; }

    public MaxioProblem(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}
