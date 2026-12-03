using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out a request: the endpoint answers with <see cref="Status"/> and <see cref="Reason"/>.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public string Reason { get; }

    public StudioException(int status, string reason, string? detail = null, Exception? inner = null)
        : base(detail ?? reason, inner)
    {
        Status = status;
        Reason = reason;
    }
}

/// <summary>A Mindbody write whose connection failed after Mindbody may have acted.</summary>
public class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(Exception inner) : base("Mindbody did not answer; the write may have been applied.", inner) { }
}
