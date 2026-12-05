using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A refusal or failure from the studio, already translated to the status our caller gets.</summary>
public class StudioProviderException : StudioException
{
    /// <summary>The studio's own status, when it answered.</summary>
    public int? ProviderStatus { get; }
    public string? Code { get; }
    /// <summary>True when the connection failed (or the studio answered 5xx / unreadably) after it may have acted.</summary>
    public bool OutcomeUnknown { get; }

    public StudioProviderException(int statusCode, string message, int? providerStatus, string? code, bool outcomeUnknown, Exception? inner)
        : base(statusCode, message, inner)
    {
        ProviderStatus = providerStatus;
        Code = code;
        OutcomeUnknown = outcomeUnknown;
    }
}

/// <summary>
/// The one place that calls Mindbody: attaches the staff token, renews it once when the studio rejects it,
/// and maps every SDK failure to one error type.
/// </summary>
public class StudioGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<StudioGateway> _logger;

    public MindbodyPublicApiClient Client { get; }

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, ILogger<StudioGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _logger = logger;
    }

    /// <summary>Runs a call that needs the staff token.</summary>
    public async Task<T> CallAsync<T>(string operation, Func<string, Task<T>> call, CancellationToken ct)
    {
        try
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException<RawError> ex) when ((int)ex.StatusCode is 401 && TokenRejected(ex))
            {
                // Refusal remedy: the cached token was revoked/expired early. Re-issue and send the call once more.
                _logger.LogWarning("Studio rejected the cached staff token on {Operation}; re-issuing", operation);
                token = await _tokens.RenewAfterRejectionAsync(token, ct);
                return await call(token);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
        {
            throw Translate(operation, ex);
        }
    }

    /// <summary>Runs a call that must go out without the staff token (GetSites refuses a token for another site id).</summary>
    public async Task<T> CallWithoutTokenAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
        {
            throw Translate(operation, ex);
        }
    }

    private static bool TokenRejected(ApiException<RawError> ex)
    {
        var code = ReadError(ex.Error).Code;
        return !string.Equals(code, "StaffMemberNotFound", StringComparison.OrdinalIgnoreCase);
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            var body = raw.ReadAsJson<ApiErrorResponseModel>();
            return (body?.Error?.Code, body?.Error?.Message);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    public StudioProviderException Translate(string operation, Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                return FromStatus(operation, api, api.StatusCode, ReadError(api.Error), ex);
            case ApiException<IssueTokenError> tokenApi:
                _logger.LogError("Studio refused the staff token request: HTTP {Status}", (int)tokenApi.StatusCode);
                return new StudioProviderException(503, "The studio could not authenticate this service.", (int)tokenApi.StatusCode, null, false, ex);
            case ResponseDeserializationException bad:
                var ok = (int)bad.StatusCode is >= 200 and < 300;
                _logger.LogError("Studio answered {Operation} with an unreadable body (HTTP {Status})", operation, (int)bad.StatusCode);
                return ok
                    ? new StudioProviderException(503, "The studio's answer could not be read.", (int)bad.StatusCode, null, true, ex)
                    : FromStatus(operation, bad, bad.StatusCode, (null, null), ex);
            case SdkTimeoutException:
                _logger.LogError("Studio did not answer {Operation} in time", operation);
                return new StudioProviderException(503, "The studio did not answer in time.", null, null, true, ex);
            case SdkConnectionException:
                _logger.LogError("Studio unreachable on {Operation}", operation);
                return new StudioProviderException(503, "The studio could not be reached.", null, null, true, ex);
            case AuthSchemeException:
                _logger.LogError("Studio credentials missing or not applicable on {Operation}", operation);
                return new StudioProviderException(503, "The studio credentials are not usable.", null, null, false, ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling the studio ({Operation})", operation);
                return new StudioProviderException(503, "The studio request failed.", null, null, true, ex);
        }
    }

    private StudioProviderException FromStatus(string operation, ApiException api, HttpStatusCode status, (string? Code, string? Message) err, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Studio refused {Operation}: HTTP {Status} {Code} {ReasonLength}", operation, code, err.Code, err.Message?.Length ?? 0);
        var reason = string.IsNullOrWhiteSpace(err.Message) ? "The studio refused the request." : err.Message!;
        return code switch
        {
            404 => new StudioProviderException(404, reason, code, err.Code, false, inner),
            409 => new StudioProviderException(409, reason, code, err.Code, false, inner),
            401 => new StudioProviderException(503, "The studio could not authenticate this service.", code, err.Code, false, inner),
            429 => new StudioProviderException(503, "The studio is busy; try again shortly.", code, err.Code, false, inner),
            >= 500 => new StudioProviderException(503, "The studio had a problem; try again.", code, err.Code, true, inner),
            403 => new StudioProviderException(422, reason, code, err.Code, false, inner),
            400 => new StudioProviderException(422, reason, code, err.Code, false, inner),
            _ => new StudioProviderException(422, reason, code, err.Code, false, inner),
        };
    }
}
