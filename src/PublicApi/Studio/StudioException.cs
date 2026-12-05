using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A failure the endpoint answers with a status and a reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }

    public StudioException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}

/// <summary>Mindbody answered with a 4xx that is about the request itself.</summary>
public class MindbodyRefusalException : StudioException
{
    public int MindbodyStatus { get; }
    public string? Code { get; }

    public MindbodyRefusalException(int mindbodyStatus, string? code, string message, Exception? inner = null)
        : base(MapStatus(mindbodyStatus), message, inner)
    {
        MindbodyStatus = mindbodyStatus;
        Code = code;
    }

    private static int MapStatus(int s) => s switch
    {
        400 => 400,
        404 => 404,
        _ => 409,
    };
}

/// <summary>A write whose connection failed: Mindbody may or may not have acted.</summary>
public class UnknownOutcomeException : StudioException
{
    public UnknownOutcomeException(string message, Exception? inner = null) : base(504, message, inner) { }
}
