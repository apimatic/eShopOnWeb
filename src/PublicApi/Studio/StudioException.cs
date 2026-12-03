using System;
using System.Net;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A failure to carry out a studio request, with the status the endpoint answers and the reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public StudioException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

public static class StudioErrors
{
    /// <summary>
    /// The one ladder that turns anything the SDK throws into a StudioException: a provider 4xx the caller can act on stays 4xx,
    /// our own credential/quota problems and transport failures are 5xx, and nothing SDK-internal reaches the wire.
    /// </summary>
    public static StudioException Translate(Exception ex, ILogger? logger = null)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ResponseDeserializationException d:
                logger?.LogError(d, "Studio response could not be read ({Status})", (int)d.StatusCode);
                return new StudioException(502, "The studio returned a response that could not be processed.", d);
            case ApiException<RawError> a:
                {
                    var (code, message) = ReadProviderError(a);
                    logger?.LogWarning("Studio call failed: HTTP {Status} {Code} {Message}", (int)a.StatusCode, code, message);
                    var status = (int)a.StatusCode;
                    if (status is 401 or 403) return new StudioException(502, "The studio refused the app's credentials.", a);
                    if (status == 429) return new StudioException(503, "The studio is busy, try again shortly.", a);
                    if (status == 404) return new StudioException(404, message ?? "Not found in the studio.", a);
                    if (status == 409) return new StudioException(409, message ?? "Conflicts with the studio's data.", a);
                    if (status is >= 400 and < 500) return new StudioException(422, message ?? "The studio refused the request.", a);
                    return new StudioException(502, "The studio is unavailable.", a);
                }
            case ApiException a:
                return new StudioException(502, "The studio is unavailable.", a);
            case SdkTimeoutException t:
                logger?.LogError(t, "Studio call timed out");
                return new StudioException(504, "The studio did not answer in time.", t);
            case SdkConnectionException c:
                logger?.LogError(c, "Studio unreachable");
                return new StudioException(502, "The studio is unreachable.", c);
            case AuthSchemeException au:
                logger?.LogError(au, "Studio credentials missing");
                return new StudioException(503, "The studio integration is not configured.", au);
            default:
                if (ex is not OperationCanceledException) logger?.LogError(ex, "Unexpected error handling a studio request");
                throw ex is OperationCanceledException ? ex : new StudioException(500, "Unexpected error.", ex);
        }
    }

    public static (string? Code, string? Message) ReadProviderError(ApiException<RawError> a)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(a.Error.ReadAsString());
            if (doc.RootElement.TryGetProperty("Error", out var e))
            {
                string? code = e.TryGetProperty("Code", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.String ? c.GetString() : null;
                string? msg = e.TryGetProperty("Message", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (Exception) { /* not JSON: no detail */ }
        return (null, null);
    }

    /// <summary>True when a write may have reached the provider although we got no usable answer.</summary>
    public static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException || ex is ResponseDeserializationException { StatusCode: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices };
}
