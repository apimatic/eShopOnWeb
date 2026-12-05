using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place where calls to Mindbody are made: it supplies the staff token, re-issues it once when Mindbody
/// rejects it, pages lists, and turns every SDK failure into a <see cref="StudioProviderException"/>.
/// </summary>
public class MindbodyGateway
{
    public const int PageSize = 200;

    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }

    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>
    /// Runs one SDK operation with the staff token. <paramref name="write"/> marks operations that may have been
    /// carried out even though no usable answer came back.
    /// </summary>
    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> operation, bool write, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await Invoke(operation, token, write, ct);
        }
        catch (StudioProviderException ex) when (ex.ProviderStatus == HttpStatusCode.Unauthorized && !ex.OutcomeUnknown)
        {
            // The token was revoked or expired early: nothing was done, so one re-issue and one resend is safe.
            _logger.LogWarning("Studio staff token rejected; issuing a new one");
            _tokens.Invalidate(token);
            token = await _tokens.GetAsync(ct);
            return await Invoke(operation, token, write, ct);
        }
    }

    private async Task<T> Invoke<T>(Func<string, CancellationToken, Task<T>> operation, string token, bool write, CancellationToken ct)
    {
        try
        {
            return await operation(token, ct);
        }
        catch (ApiException<RawError> ex)
        {
            var (code, message) = ReadError(ex.Error);
            _logger.LogWarning("Studio call {Method} {Uri} answered {Status} code={Code} reason={Reason}", ex.Method, ex.RequestUri, (int)ex.StatusCode, code, ex.Error.StatusCode);
            throw new StudioProviderException(ex.StatusCode, code, message, write && (int)ex.StatusCode >= 500, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var success = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogError(ex, "Studio call {Method} {Uri} returned an unreadable body ({Status})", ex.Method, ex.RequestUri, (int)ex.StatusCode);
            throw new StudioProviderException(ex.StatusCode, null, null, write && (success || (int)ex.StatusCode >= 500), ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Studio call {Method} {Uri} produced no answer", ex.Method, ex.RequestUri);
            throw new StudioProviderException(null, null, null, write, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Studio credentials are missing or could not be applied");
            throw new StudioProviderException(null, null, null, false, ex);
        }
        catch (ApiException ex)
        {
            _logger.LogError(ex, "Studio call {Method} {Uri} failed ({Status})", ex.Method, ex.RequestUri, (int)ex.StatusCode);
            throw new StudioProviderException(ex.StatusCode, null, null, write && (int)ex.StatusCode >= 500, ex);
        }
    }

    private static (string? Code, string? Message) ReadError(RawError error)
    {
        try
        {
            var body = error.ReadAsJson<ApiErrorResponseModel>();
            return (body?.Error?.Code, body?.Error?.Message);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// Walks a limit/offset list to its end. A walk that hits the page cap throws rather than return a list that
    /// only looks complete.
    /// </summary>
    public async Task<List<T>> PageAsync<T>(Func<int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, int maxPages, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < maxPages; page++)
        {
            var (items, total) = await fetch(PageSize, offset, ct);
            var count = items?.Count ?? 0;
            if (items is not null)
                all.AddRange(items);
            offset += count;
            if (count == 0 || total is null || offset >= total.Value)
                return all;
        }

        throw StudioException.Unprocessable("The result is too large to return; narrow the request.");
    }
}
