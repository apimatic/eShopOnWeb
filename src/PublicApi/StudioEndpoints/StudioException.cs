using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the app cannot carry out: answered as a 4xx/5xx with a reason.</summary>
public class StudioException : Exception
{
    public StudioException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
        Reason = reason;
    }

    public int Status { get; }
    public string Reason { get; }

    public static StudioException BadRequest(string reason) => new(400, reason);
    public static StudioException NotFound(string reason) => new(404, reason);
    public static StudioException Conflict(string reason) => new(409, reason);
}

/// <summary>A failure while talking to Mindbody; a write that raised one has an unknown outcome until re-read.</summary>
public sealed class ProviderException : StudioException
{
    public ProviderException(int status, string reason, Exception? inner = null) : base(status, reason, inner) { }
}
