using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>An answer the app gives instead of carrying out a request: a 4xx (or 5xx when the studio is the problem) with a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    /// <summary>True when a write may have reached Mindbody although we got no clear answer.</summary>
    public bool Ambiguous { get; init; }

    public StudioException(int statusCode, string code, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public static StudioException BadRequest(string reason, string code = "InvalidRequest") => new(400, code, reason);
    public static StudioException NotFound(string reason, string code = "NotFound") => new(404, code, reason);
    public static StudioException Conflict(string reason, string code = "Conflict") => new(409, code, reason);
    public static StudioException Unprocessable(string reason, string code = "Refused") => new(422, code, reason);
}

public static class StudioErrors
{
    /// <summary>One ladder, used at every call site: SDK failure kind to our status and a caller-safe reason.</summary>
    public static StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ApiException<RawError> api:
                return FromApi(api, api.Error);
            case ResponseDeserializationException de:
                return new StudioException(502, "StudioUnreadable", "The studio returned a response that could not be processed.", de)
                { Ambiguous = (int)de.StatusCode is >= 200 and < 300 || (int)de.StatusCode >= 500 };
            case ApiException other:
                return new StudioException(502, "StudioError", "The studio could not process the request.", other) { Ambiguous = (int)other.StatusCode >= 500 };
            case SdkTimeoutException t:
                return new StudioException(504, "StudioTimeout", "The studio did not answer in time.", t) { Ambiguous = true };
            case SdkConnectionException c:
                return new StudioException(502, "StudioUnreachable", "The studio could not be reached.", c) { Ambiguous = true };
            case AuthSchemeException a:
                return new StudioException(502, "StudioAuth", "The studio rejected this application's credentials.", a);
            default:
                return new StudioException(500, "Unexpected", "Unexpected error.", ex);
        }
    }

    private static StudioException FromApi(ApiException<RawError> api, RawError raw)
    {
        string? code = null, message = null;
        try
        {
            var body = raw.ReadAsJson<ApiErrorResponseModel>();
            code = body?.Error?.Code;
            message = body?.Error?.Message;
        }
        catch (Exception)
        {
            // not a Mindbody error body (gateway / proxy); the status alone decides
        }
        code ??= "StudioError";
        int status = (int)api.StatusCode;
        if (status is 401 or 403)
            return new StudioException(502, "StudioAuth", "The studio rejected this application's credentials.", api);
        if (status == 429)
            return new StudioException(503, "StudioBusy", "The studio is busy, try again shortly.", api);
        if (status >= 500)
            return new StudioException(502, code, "The studio is unavailable.", api) { Ambiguous = true };
        if (status == 404)
            return new StudioException(404, code, message ?? "Not found at the studio.", api);
        return new StudioException(422, code, message ?? "The studio refused the request.", api);
    }

    public static bool IsAuthRefusal(Exception ex) =>
        ex is ApiException<RawError> a && (a.StatusCode == HttpStatusCode.Unauthorized || a.StatusCode == HttpStatusCode.Forbidden);
}

/// <summary>The caller's total budget for one request, linked to the client's own cancellation.</summary>
public static class StudioBudget
{
    public static async Task<T> Run<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(StudioServiceCollectionExtensions.RequestBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "Timeout", "The request took too long; try again.") { Ambiguous = true };
        }
    }
}
