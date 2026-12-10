using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place calls to the studio system go through: adds the staff token, re-issues it once when rejected,
/// bounds the whole request, and turns provider failures into <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    /// <summary>Total time one request may take; the mobile app resends when it hears nothing.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    private readonly StaffTokenService _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(StaffTokenService tokens, ILogger<MindbodyGateway> logger)
    {
        _tokens = tokens;
        _logger = logger;
    }

    public string SiteId => _tokens.SiteId;

    /// <summary>One provider call with the staff token; a rejected token is replaced once. Args: siteId, token, ct.</summary>
    public async Task<T> Call<T>(Func<string, string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await call(SiteId, token, ct);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            _logger.LogWarning("The studio system rejected the staff token; issuing a new one");
            await _tokens.InvalidateAsync(token, ct);
            token = await _tokens.GetAsync(ct);
            return await call(SiteId, token, ct);
        }
    }

    /// <summary>A read: stops when the caller hangs up or the budget is spent.</summary>
    public Task<T> Read<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted) =>
        Run(work, requestAborted);

    /// <summary>A write: runs on the budget alone, so a caller that hangs up cannot cut it after the provider acted.</summary>
    public Task<T> Write<T>(Func<CancellationToken, Task<T>> work) => Run(work, CancellationToken.None);

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> work, CancellationToken caller)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            if (caller.IsCancellationRequested && ex is OperationCanceledException) throw;
            throw Translate(ex);
        }
    }

    private StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case OperationCanceledException:
                _logger.LogWarning("Studio request exceeded its {Budget} budget", Budget);
                return new StudioException(503, "The studio system did not answer in time. Please try again.", true, ex);
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Studio system answered with a body that could not be read (status {Status})", (int)rde.StatusCode);
                return (int)rde.StatusCode is >= 400 and < 500
                    ? new StudioException((int)rde.StatusCode, "The studio system refused the request.", false, ex)
                    : new StudioException(503, "The studio system gave an answer that could not be read. Please try again.", true, ex);
            case ApiException api:
                return FromApi(api);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Studio system unreachable");
                return new StudioException(503, "The studio system is unreachable right now. Please try again.", true, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials are missing or were refused");
                return new StudioException(503, "The studio system is unavailable right now.", true, ex);
            default:
                _logger.LogError(ex, "Unexpected failure talking to the studio system");
                return new StudioException(503, "The studio system is unavailable right now.", true, ex);
        }
    }

    private StudioException FromApi(ApiException api)
    {
        var status = (int)api.StatusCode;
        string? code = null, message = null;
        if (api is ApiException<RawError> raw)
        {
            (code, message) = ReadError(raw.Error);
        }
        else if (api is ApiException<MindbodyPublicApi.Errors.IssueTokenError>)
        {
            _logger.LogError("The studio system refused to issue a staff token ({Status})", status);
            return new StudioException(503, "The studio system is unavailable right now.", true, api);
        }

        _logger.LogWarning("Studio system answered {Status} {Code}: {Message}", status, code, message);

        // Our own credentials or our own quota, or the provider failing: the caller did nothing wrong.
        if (status is 401 or 403 or 429 || status >= 500)
            return new StudioException(503, "The studio system is unavailable right now. Please try again.", true, api);

        var reason = string.IsNullOrWhiteSpace(message) ? "The studio system refused the request." : message!;
        return new StudioException(status, reason, false, api);
    }

    private static (string? Code, string? Message) ReadError(RawError error)
    {
        try
        {
            using var doc = JsonDocument.Parse(error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                return (e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null,
                        e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null);
            }
        }
        catch (Exception)
        {
            // not JSON: no detail to pass on
        }
        return (null, null);
    }
}
