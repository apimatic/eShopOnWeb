using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A request the app cannot carry out: becomes a 4xx answer with a reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public string Code { get; }

    public StudioException(int status, string code, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
        Code = code;
    }

    public static StudioException BadRequest(string message, string code = "invalid_request") => new(400, code, message);
    public static StudioException NotFound(string message, string code = "not_found") => new(404, code, message);
    public static StudioException Refused(string message, string code = "refused") => new(422, code, message);
    public static StudioException Unavailable(string message, string code = "studio_unavailable", Exception? inner = null) => new(424, code, message, inner);
}

/// <summary>A Mindbody write whose connection failed or whose answer was unreadable: it may have landed.</summary>
public sealed class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(string message, Exception inner)
        : base((int)HttpStatusCode.FailedDependency, "outcome_unknown", message, inner) { }
}
