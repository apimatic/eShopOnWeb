using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out the request: answered as <see cref="Status"/> with <see cref="Reason"/>.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public string Reason => Message;

    public StudioException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
    }

    public static StudioException BadRequest(string reason) => new(400, reason);
    public static StudioException NotFound(string reason) => new(404, reason);
    public static StudioException Conflict(string reason) => new(409, reason);
    public static StudioException Unprocessable(string reason) => new(422, reason);
}

/// <summary>
/// A write whose connection failed (or whose answer could not be read) after the provider may have acted.
/// The caller settles it by re-reading, it is never reported as a failure.
/// </summary>
public class MindbodyUnknownOutcomeException : Exception
{
    public MindbodyUnknownOutcomeException(string message, Exception? inner = null) : base(message, inner) { }
}
