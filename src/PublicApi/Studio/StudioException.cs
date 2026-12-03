using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request: a 4xx status and a reason.</summary>
public class StudioException : Exception
{
    public StudioException(int status, string reason, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
        Reason = reason;
    }

    public int Status { get; }
    public string Reason { get; }

    public static StudioException BadRequest(string reason, string message) => new(400, reason, message);
    public static StudioException NotFound(string reason, string message) => new(404, reason, message);
    public static StudioException Conflict(string reason, string message) => new(409, reason, message);

    /// <summary>The studio (Mindbody) could not be used: 424 Failed Dependency, still a 4xx.</summary>
    public static StudioException Dependency(string reason, string message, Exception? inner = null) => new(424, reason, message, inner);
}

/// <summary>A write was sent and its outcome is unknown (connection failure, timeout, unreadable answer, 5xx).</summary>
public class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(string operation, Exception inner) : base($"{operation}: outcome unknown", inner) { }
}
