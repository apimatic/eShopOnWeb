using System;
using System.Net;
using System.Text.Json;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The app cannot carry out a request: carries the HTTP status and the reason the caller is given.
/// </summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public static StudioException BadRequest(string message) => new(400, message);
    public static StudioException NotFound(string message) => new(404, message);
    public static StudioException Conflict(string message) => new(409, message);

    /// <summary>
    /// Maps anything the Mindbody SDK can throw onto a status and a caller-safe reason.
    /// Returns null for exceptions that are not Mindbody failures.
    /// </summary>
    public static StudioException? FromSdk(Exception ex)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case SdkTimeoutException:
                return new StudioException(504, "The studio system did not answer in time. Try again.", ex);
            case SdkConnectionException:
                return new StudioException(502, "The studio system could not be reached. Try again.", ex);
            case AuthSchemeException:
                return new StudioException(502, "The studio system is not available right now.", ex);
            case ResponseDeserializationException:
                return new StudioException(502, "The studio system returned a response that could not be processed.", ex);
            case ApiException api:
                var code = (int)api.StatusCode;
                // Our own credentials, or our own quota: the caller did nothing wrong.
                if (code is 401 or 403)
                {
                    return new StudioException(502, "The studio system is not available right now.", ex);
                }
                if (code == 429)
                {
                    return new StudioException(503, "The studio system is busy. Try again shortly.", ex);
                }
                if (code == 404)
                {
                    return new StudioException(404, Reason(api) ?? "Not found in the studio system.", ex);
                }
                if (code is >= 400 and < 500)
                {
                    return new StudioException(422, Reason(api) ?? "The studio system refused the request.", ex);
                }
                return new StudioException(502, "The studio system failed to process the request.", ex);
            default:
                return null;
        }
    }

    public static string? Reason(ApiException ex)
    {
        if (ex is not ApiException<RawError> raw)
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var message = err.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                var code = err.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                if (!string.IsNullOrWhiteSpace(message))
                {
                    return string.IsNullOrWhiteSpace(code) ? message : $"{message} ({code})";
                }
            }
        }
        catch (Exception)
        {
            // body was not JSON: no reason to offer
        }
        return null;
    }
}
