using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The app cannot carry out a studio request; answered as a 4xx (or 5xx for provider trouble) with a reason.</summary>
public class StudioException : Exception
{
    public StudioException(HttpStatusCode status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }

    public HttpStatusCode Status { get; }

    public static StudioException BadRequest(string message) => new(HttpStatusCode.BadRequest, message);
    public static StudioException NotFound(string message) => new(HttpStatusCode.NotFound, message);
    public static StudioException Conflict(string message) => new(HttpStatusCode.Conflict, message);
}

/// <summary>Mindbody answered with an error status.</summary>
public sealed class MindbodyRefusalException : StudioException
{
    public MindbodyRefusalException(int providerStatus, string? code, string? providerMessage, Exception? inner = null)
        : base(Map(providerStatus), "Mindbody refused the request" + (string.IsNullOrWhiteSpace(providerMessage) ? "." : $": {providerMessage}"), inner)
    {
        ProviderStatus = providerStatus;
        Code = code;
    }

    public int ProviderStatus { get; }
    public string? Code { get; }

    private static HttpStatusCode Map(int providerStatus) => providerStatus switch
    {
        // Our own credentials or permissions: the caller can neither cause nor fix it.
        401 or 403 => HttpStatusCode.FailedDependency,
        429 => HttpStatusCode.ServiceUnavailable,
        400 => HttpStatusCode.BadRequest,
        404 => HttpStatusCode.NotFound,
        >= 400 and < 500 => HttpStatusCode.Conflict,
        _ => HttpStatusCode.BadGateway,
    };
}

/// <summary>Mindbody did not answer (connection, timeout) or answered with something unreadable: a write's outcome is unknown.</summary>
public sealed class MindbodyUnreachableException : StudioException
{
    public MindbodyUnreachableException(string message, Exception? inner = null)
        : base(HttpStatusCode.GatewayTimeout, message, inner)
    {
    }
}
