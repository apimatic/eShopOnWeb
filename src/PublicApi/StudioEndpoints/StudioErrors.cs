using System;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// One mapping from failure kind to caller-facing status. The caller's own mistakes and refusals the studio
/// gives for their request are 4xx with the reason; our credentials, quota, outages and unreadable answers are 5xx.
/// </summary>
public static class StudioErrors
{
    public static bool TryTranslate(Exception ex, HttpContext ctx, out int status, out string reason)
    {
        var log = ctx.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Studio");
        switch (ex)
        {
            case StudioException s:
                (status, reason) = (s.Status, s.Message);
                return true;

            case BadHttpRequestException:
                (status, reason) = (400, "The request body is missing or is not valid JSON of the expected shape.");
                return true;

            case ApiException<RawError> api:
                {
                    var code = (int)api.StatusCode;
                    var (msg, errCode) = ReadError(api.Error);
                    log?.LogWarning("Mindbody refused {Method} with {Status} {Code}", api.Method, code, errCode);
                    if (code == 401 || code == 403 || code == 429) { (status, reason) = (503, "The studio system is temporarily unavailable."); return true; }
                    if (code >= 400 && code < 500)
                    {
                        status = code == 404 ? 404 : code == 409 ? 409 : 400;
                        reason = msg ?? "The studio system could not carry out the request.";
                        return true;
                    }
                    (status, reason) = (502, "The studio system failed to answer correctly.");
                    return true;
                }

            case ApiException api: // includes ResponseDeserializationException
                log?.LogWarning("Mindbody answer unreadable: {Status}", (int)api.StatusCode);
                (status, reason) = ((int)api.StatusCode >= 400 && (int)api.StatusCode < 500 ? 400 : 502,
                    "The studio system answered in a way this app could not process.");
                return true;

            case SdkTimeoutException:
                (status, reason) = (504, "The studio system did not answer in time; please try again.");
                return true;

            case SdkException:
                log?.LogWarning(ex, "Mindbody call failed");
                (status, reason) = (502, "The studio system is unreachable; please try again.");
                return true;

            case OperationCanceledException when !ctx.RequestAborted.IsCancellationRequested:
                (status, reason) = (504, "The studio system did not answer in time; please try again.");
                return true;
        }
        status = 0; reason = "";
        return false;
    }

    private static (string? Message, string? Code) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.TryGetProperty("Error", out var e))
                return (e.TryGetProperty("Message", out var m) ? m.GetString() : null,
                        e.TryGetProperty("Code", out var c) ? c.GetString() : null);
        }
        catch (Exception) { /* a body that is not the documented error shape */ }
        return (null, null);
    }
}
