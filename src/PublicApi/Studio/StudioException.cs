using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The app cannot carry out a request. <see cref="Status"/> is the HTTP status the endpoint answers
/// with and <see cref="Exception.Message"/> the reason shown to the caller.
/// </summary>
public class StudioException : Exception
{
    public int Status { get; }
    public string? Code { get; }

    /// <summary>True when a write may or may not have reached Mindbody (no usable answer).</summary>
    public bool OutcomeUnknown { get; }

    /// <summary>Mindbody answered with a success status but the body could not be read: the call took effect.</summary>
    public bool AnsweredSuccess { get; }

    public StudioException(int status, string reason, string? code = null, bool outcomeUnknown = false, Exception? inner = null, bool answeredSuccess = false)
        : base(reason, inner)
    {
        Status = status;
        Code = code;
        OutcomeUnknown = outcomeUnknown;
        AnsweredSuccess = answeredSuccess;
    }

    public static StudioException BadRequest(string reason) => new(400, reason);
    public static StudioException NotFound(string reason) => new(404, reason);
    public static StudioException Conflict(string reason) => new(409, reason);
    public static StudioException Unprocessable(string reason) => new(422, reason);
    public static StudioException Unavailable(string reason, Exception? inner = null) => new(503, reason, inner: inner);
}
