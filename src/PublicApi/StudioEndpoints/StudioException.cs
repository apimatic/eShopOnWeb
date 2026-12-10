using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out a studio request; the endpoint answers with <see cref="Status"/> and the message.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public string? ProviderCode { get; init; }

    public StudioException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

/// <summary>A write whose connection failed after Mindbody may already have acted.</summary>
public sealed class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(string message, Exception? inner = null) : base(503, message, inner) { }
}
