using System;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Translates everything the SDK raises into a <see cref="StudioException"/> (one ladder, used by every call).</summary>
public static class MindbodyErrors
{
    private sealed class ErrorBody
    {
        [JsonPropertyName("Error")] public ErrorInner? Error { get; set; }
    }

    private sealed class ErrorInner
    {
        [JsonPropertyName("Message")] public string? Message { get; set; }
        [JsonPropertyName("Code")] public string? Code { get; set; }
    }

    public static Exception Translate(Exception ex, bool write, ILogger logger)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case OperationCanceledException:
                return ex;
            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, ReadMessage(api.Error), write, api, logger);
            case ApiException<MindbodyPublicApi.Errors.IssueTokenError> api:
                logger.LogError("Mindbody rejected the staff credentials (HTTP {Status}).", (int)api.StatusCode);
                return new StudioException(502, "The studio service rejected this application's credentials.", api);
            case ResponseDeserializationException de:
                // 2xx: outcome unknown (the call may have succeeded). Otherwise: rejected, only the detail was lost.
                logger.LogError("Mindbody answered HTTP {Status} with a body that could not be read.", (int)de.StatusCode);
                return FromStatus(de.StatusCode, null, write, de, logger);
            case ApiException other:
                return FromStatus(other.StatusCode, null, write, other, logger);
            case SdkTimeoutException to:
                logger.LogError(to, "Mindbody did not answer in time.");
                return new StudioException(504, "The studio service did not answer in time.", to, write);
            case SdkConnectionException conn:
                logger.LogError(conn, "Mindbody is unreachable.");
                return new StudioException(502, "The studio service is unreachable.", conn, write);
            case AuthSchemeException auth:
                logger.LogError(auth, "Mindbody credentials are not configured or could not be applied.");
                return new StudioException(500, "The studio integration is not configured.", auth);
            case SdkException sdk:
                logger.LogError(sdk, "Unexpected SDK failure.");
                return new StudioException(502, "The studio service failed.", sdk, write);
            default:
                return new StudioException(500, "Unexpected error.", ex);
        }
    }

    /// <summary>The Mindbody error code (for example "DeniedAccess"), when the exception carries one.</summary>
    public static string? ReadCode(Exception ex)
    {
        if (ex is not ApiException<RawError> api) return null;
        try
        {
            return JsonSerializer.Deserialize<ErrorBody>(api.Error.ReadAsString())?.Error?.Code;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadMessage(RawError raw)
    {
        try
        {
            return JsonSerializer.Deserialize<ErrorBody>(raw.ReadAsString())?.Error?.Message;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static StudioException FromStatus(HttpStatusCode status, string? message, bool write, Exception inner, ILogger logger)
    {
        var code = (int)status;
        logger.LogWarning("Mindbody answered HTTP {Status}: {Message}", code, message);
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio rejected the request." : message!;
        return code switch
        {
            401 or 403 => new StudioException(502, "The studio service rejected this application's credentials.", inner),
            404 => new StudioException(404, reason, inner),
            408 or 504 => new StudioException(504, "The studio service did not answer in time.", inner, write),
            409 => new StudioException(409, reason, inner),
            429 => new StudioException(503, "The studio service is busy, try again shortly.", inner) { RetryAfterSeconds = 5 },
            >= 400 and < 500 => new StudioException(code == 400 ? 422 : code, reason, inner),
            >= 200 and < 300 => new StudioException(502, "The studio service answered with something unreadable.", inner, write),
            _ => new StudioException(502, "The studio service failed.", inner, write),
        };
    }
}
