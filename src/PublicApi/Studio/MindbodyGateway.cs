using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place where calls to the studio get the staff token and where every SDK failure is turned
/// into either a <see cref="StudioException"/> (a status and a caller-safe reason) or, for a write that
/// may have gone through, an <see cref="OutcomeUnknownException"/>.
/// </summary>
public class MindbodyGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public string SiteId { get; }

    public MindbodyGateway(StaffTokenProvider tokens, IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        _tokens = tokens;
        _logger = logger;
        SiteId = settings.Value.SiteId!;
    }

    /// <summary>A read: connection trouble is a plain failure.</summary>
    public Task<T> ReadAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
        => ExecuteAsync(call, isWrite: false, ct);

    /// <summary>A write: connection trouble means the studio may have acted.</summary>
    public Task<T> WriteAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
        => ExecuteAsync(call, isWrite: true, ct);

    /// <summary>Failure translation for work that fetches its own token.</summary>
    public async Task<T> GuardAsync<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call(ct);
        }
        catch (Exception ex) when (ex is SdkException or InvalidOperationException)
        {
            throw Translate(ex, isWrite: false);
        }
    }

    private async Task<T> ExecuteAsync<T>(Func<string, CancellationToken, Task<T>> call, bool isWrite, CancellationToken ct)
    {
        string token;
        try
        {
            token = await _tokens.GetAsync(ct);
        }
        catch (Exception ex) when (ex is SdkException or InvalidOperationException)
        {
            throw Translate(ex, isWrite: false);
        }

        try
        {
            try
            {
                return await call(token, ct);
            }
            catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // The token may have been revoked or expired early. The studio did nothing, so re-issue and go again once.
                _logger.LogWarning("Studio refused the staff token with {Status}; issuing a new one", (int)ex.StatusCode);
                token = await _tokens.ReplaceAsync(token, ct);
                return await call(token, ct);
            }
        }
        catch (Exception ex) when (ex is SdkException or InvalidOperationException)
        {
            throw Translate(ex, isWrite);
        }
    }

    private Exception Translate(Exception ex, bool isWrite)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                return FromStatus(api, ReadReason(api.Error), api.Error);
            case ResponseDeserializationException bad:
                if (isWrite && (int)bad.StatusCode is >= 200 and < 300)
                {
                    _logger.LogError(bad, "Unreadable success answer from the studio");
                    return new OutcomeUnknownException("The studio's answer could not be read.", bad);
                }
                return FromStatus(bad, null, null);
            case ApiException other:
                return FromStatus(other, null, null);
            case SdkTimeoutException timeout:
                _logger.LogError(timeout, "Studio call timed out");
                return isWrite
                    ? new OutcomeUnknownException("The studio did not answer in time.", timeout)
                    : new StudioException(504, "The studio did not answer in time. Please try again.", timeout);
            case SdkConnectionException conn:
                _logger.LogError(conn, "Studio call failed to connect");
                return isWrite
                    ? new OutcomeUnknownException("The studio could not be reached reliably.", conn)
                    : new StudioException(502, "The studio could not be reached. Please try again.", conn);
            default:
                // Missing credentials or a token the studio did not issue: ours to fix, not the caller's.
                _logger.LogError(ex, "Studio call could not be made");
                return new StudioException(502, "The studio is unavailable.", ex);
        }
    }

    private Exception FromStatus(ApiException ex, ApiErrorModel? reason, RawError? raw)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Studio answered {Status} code={Code} reason={ReasonCode} message={Message}",
            status, reason?.Code, reason?.ReasonCode, reason?.Message);

        // Our credentials or our quota: the caller did nothing wrong and cannot fix it.
        if (status is 401 or 403)
            return new StudioException(502, "The studio is unavailable.", ex);
        if (status is 408 or 425 or 429)
            return new StudioException(503, "The studio is busy. Please try again shortly.", ex);
        if (status is >= 400 and < 500)
        {
            var message = string.IsNullOrWhiteSpace(reason?.Message)
                ? "The studio rejected the request."
                : reason!.Message!;
            return new StudioException(status is 404 or 409 ? status : 400, message, ex);
        }
        return new StudioException(502, "The studio is unavailable.", ex);
    }

    private static ApiErrorModel? ReadReason(RawError raw)
    {
        try
        {
            return raw.ReadAsJson<ApiErrorResponseModel>()?.Error;
        }
        catch (System.Text.Json.JsonException)
        {
            return null; // not JSON (a gateway answer, say): only the status is known
        }
    }
}
