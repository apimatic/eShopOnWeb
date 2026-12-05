using System;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>One place that turns SDK failures into <see cref="StudioException"/>.</summary>
public static class MindbodyErrors
{
    public static StudioException Translate(Exception ex, string operation, ILogger logger)
    {
        switch (ex)
        {
            case StudioException se:
                return se;

            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, ReadMessage(api.Error, out var code), code, operation, logger, api);

            case ResponseDeserializationException de:
                if ((int)de.StatusCode >= 200 && (int)de.StatusCode < 300)
                {
                    logger.LogError("Mindbody {Operation}: unreadable {Status} response", operation, (int)de.StatusCode);
                    return new StudioException(502, "The studio service answered with something we could not read.", de)
                    { OutcomeUnknown = true };
                }
                return FromStatus(de.StatusCode, null, null, operation, logger, de);

            case SdkTimeoutException:
                logger.LogError("Mindbody {Operation}: no answer in time", operation);
                return new StudioException(504, "The studio service did not answer in time.", ex) { OutcomeUnknown = true };

            case SdkConnectionException:
                logger.LogError("Mindbody {Operation}: connection failure", operation);
                return new StudioException(504, "The studio service could not be reached.", ex) { OutcomeUnknown = true };

            case AuthSchemeException:
                logger.LogError("Mindbody {Operation}: credentials missing or could not be applied", operation);
                return new StudioException(502, "The studio service is unavailable.", ex) { ProviderAuthFailure = true };

            case ApiException other: // typed errors (e.g. IssueToken)
                return FromStatus(other.StatusCode, null, null, operation, logger, other);

            default:
                throw ex is OperationCanceledException ? ex : new StudioException(500, "Unexpected error.", ex);
        }
    }

    private static StudioException FromStatus(HttpStatusCode status, string? message, string? code, string operation, ILogger logger, Exception inner)
    {
        var s = (int)status;
        logger.LogWarning("Mindbody {Operation} refused: HTTP {Status} code {Code}", operation, s, code);
        if (s is 401 or 403)
        {
            // Our credentials, not the caller's fault.
            return new StudioException(502, "The studio service is unavailable.", inner) { ProviderAuthFailure = true };
        }
        if (s == 429)
        {
            return new StudioException(503, "The studio service is busy. Try again shortly.", inner);
        }
        if (s >= 400 && s < 500)
        {
            var reason = string.IsNullOrWhiteSpace(message) ? "The studio rejected the request." : message!;
            return new StudioException(s == 404 ? 404 : 422, reason, inner) { ProviderRefused = true };
        }
        return new StudioException(502, "The studio service is unavailable.", inner);
    }

    private static string? ReadMessage(RawError raw, out string? code)
    {
        code = null;
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(p.Name, "error", StringComparison.OrdinalIgnoreCase)) continue;
                if (p.Value.ValueKind != JsonValueKind.Object) return null;
                string? msg = null;
                foreach (var f in p.Value.EnumerateObject())
                {
                    if (string.Equals(f.Name, "Message", StringComparison.OrdinalIgnoreCase) && f.Value.ValueKind == JsonValueKind.String)
                        msg = f.Value.GetString();
                    if (string.Equals(f.Name, "Code", StringComparison.OrdinalIgnoreCase) && f.Value.ValueKind == JsonValueKind.String)
                        code = f.Value.GetString();
                }
                return msg;
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            // body is not JSON; no detail
        }
        return null;
    }
}
