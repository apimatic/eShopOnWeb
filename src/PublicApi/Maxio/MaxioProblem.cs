using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A request the app cannot carry out; answered as a 4xx with the reason.</summary>
public class MaxioProblem : Exception
{
    public int Status { get; }

    public MaxioProblem(int status, string reason) : base(reason)
    {
        Status = status;
    }
}
