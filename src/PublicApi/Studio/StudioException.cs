using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out: answered as a 4xx with a reason.</summary>
public class StudioException : Exception
{
    public StudioException(int status, string code, string message, bool outcomeUnknown = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
        OutcomeUnknown = outcomeUnknown;
    }

    public int Status { get; }
    public string Code { get; }

    /// <summary>The call to Mindbody failed after the write may already have been applied.</summary>
    public bool OutcomeUnknown { get; }

    public static StudioException BadRequest(string code, string message) => new(400, code, message);
    public static StudioException NotFound(string code, string message) => new(404, code, message);
    public static StudioException Conflict(string code, string message) => new(409, code, message);
    public static StudioException Unprocessable(string code, string message) => new(422, code, message);
}
