using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The single place SDK calls are made and SDK failures become app failures. Every call carries the
/// staff token; a refused token is replaced once. Writes are never resent by the SDK, and a write
/// whose answer is lost surfaces as <see cref="StudioOutcomeUnknownException"/> so the caller can settle it.
/// </summary>
public sealed class MindbodyGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, MindbodySettings settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        SiteId = settings.SiteId!;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    public Task<T> ReadAsync<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct) =>
        RunAsync(call, new RequestOptions { MaxRetries = 2 }, write: false, ct);

    public Task<T> WriteAsync<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct) =>
        RunAsync(call, new RequestOptions { MaxRetries = 0 }, write: true, ct);

    private async Task<T> RunAsync<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, RequestOptions options, bool write, CancellationToken ct)
    {
        var token = await _tokens.GetTokenAsync(ct);
        try
        {
            try
            {
                return await call(token, options, ct);
            }
            catch (ApiException ex) when ((int)ex.StatusCode is 401 or 403 && !ct.IsCancellationRequested)
            {
                // The studio refused the token (nothing was processed): replace it and try once more.
                token = await _tokens.GetTokenAsync(ct, rejected: token);
                return await call(token, options, ct);
            }
        }
        catch (StudioException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Unknown(write, new TimeoutException("budget"), 504, "The studio did not answer in time.");
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            _logger.LogError("Studio answer could not be read for {Method} {Uri}", ex.Method, ex.RequestUri?.AbsolutePath);
            throw Unknown(write, ex, 502, "The studio answered in a way the app could not read.");
        }
        catch (ApiException ex) // typed or raw error, or an unreadable error body: the status is what matters
        {
            throw Refusal(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("Studio call timed out: {Method} {Uri}", ex.Method, ex.RequestUri?.AbsolutePath);
            throw Unknown(write, ex, 504, "The studio did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("Studio unreachable: {Method} {Uri}", ex.Method, ex.RequestUri?.AbsolutePath);
            throw Unknown(write, ex, 503, "The studio is unreachable.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("Studio credentials are missing or were not accepted: {Message}", ex.GetType().Name);
            throw new StudioException(502, "The studio is unavailable.", ex);
        }
    }

    private static StudioException Unknown(bool write, Exception inner, int status, string reason) =>
        write ? new StudioOutcomeUnknownException(inner) : new StudioException(status, reason, inner);

    private StudioException Refusal(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        string? code = null, message = null;
        if (ex is ApiException<RawError> raw)
        {
            try
            {
                var body = raw.Error.ReadAsJson<ApiErrorResponseModel>();
                code = body?.Error?.Code;
                message = body?.Error?.Message;
            }
            catch (JsonException) { /* not JSON: keep the generic reason */ }
        }
        _logger.LogWarning("Studio refused {Method} {Uri}: HTTP {Status} {Code}", ex.Method, ex.RequestUri?.AbsolutePath, status, code);
        return status switch
        {
            401 or 403 or 429 => new StudioException(503, "The studio is temporarily unavailable.", ex),
            404 => new StudioException(404, message ?? "The studio could not find what was asked for.", ex),
            >= 400 and < 500 => new StudioException(422, message ?? "The studio refused the request.", ex),
            _ => new StudioException(502, "The studio is unavailable.", ex),
        };
    }
}
