using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A refusal the app answers explicitly as a 4xx/5xx with a reason (never an unhandled 500).</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public StudioException(int status, string reason, Exception? inner = null) : base(reason, inner) { Status = status; }
}
