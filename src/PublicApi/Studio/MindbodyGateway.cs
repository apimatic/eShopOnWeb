using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place Mindbody is called from. It supplies the site id and the staff token, re-issues the token once when
/// Mindbody rejects it, and turns every SDK failure into either a StudioException (an HTTP status plus a reason) or,
/// for a write that may already have landed, a MindbodyUnknownOutcomeException for the caller to settle.
/// </summary>
public sealed class MindbodyGateway
{
    public const int PageSize = 100;

    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }
    public int SiteIdNumber { get; }

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _logger = logger;
        SiteId = settings.Value.SiteId!;
        SiteIdNumber = settings.Value.SiteIdNumber;
        var headers = new[] { new HeaderParam("SiteId", SiteId) };
        _readOptions = new RequestOptions { Headers = headers };
        _writeOptions = new RequestOptions { Headers = headers, MaxRetries = 0 };
    }

    // Every call names the site in a SiteId header: the sites list has no such member on its request record, and
    // Mindbody refuses a staff token whose site differs from the requested one.
    private readonly RequestOptions _readOptions;
    // A write is sent once by the SDK: the studio's bookings are not safe to resend blindly.
    private readonly RequestOptions _writeOptions;

    public Task<T> ReadAsync<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct)
        => ExecuteAsync(call, isWrite: false, ct);

    public Task<T> WriteAsync<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct)
        => ExecuteAsync(call, isWrite: true, ct);

    private async Task<T> ExecuteAsync<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, bool isWrite,
        CancellationToken ct)
    {
        var options = isWrite ? _writeOptions : _readOptions;
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetTokenAsync(ct);
            try
            {
                return await call(token, options, ct);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // A 401 means the request was not processed, so sending it again with a new token is safe.
                _tokens.Invalidate(token);
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex, isWrite);
            }
            catch (ResponseDeserializationException ex)
            {
                var is2xx = (int)ex.StatusCode is >= 200 and < 300;
                _logger.LogError(ex, "Mindbody answered {Status} with a body that could not be read.", (int)ex.StatusCode);
                if (isWrite && (is2xx || (int)ex.StatusCode >= 500))
                    throw new MindbodyUnknownOutcomeException("The studio's answer could not be read.", ex);
                throw StudioException.Unavailable("The studio system answered in a way the app could not read.", ex);
            }
            catch (SdkConnectionException ex)   // includes SdkTimeoutException
            {
                _logger.LogWarning(ex, "Mindbody did not answer ({Kind}).", ex.GetType().Name);
                if (isWrite)
                    throw new MindbodyUnknownOutcomeException("The studio did not answer in time.", ex);
                throw StudioException.Unavailable("The studio system did not answer in time.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Mindbody credentials are missing or could not be applied.");
                throw StudioException.Unavailable("The studio system is not configured correctly.", ex);
            }
        }
    }

    private Exception Translate(ApiException<RawError> ex, bool isWrite)
    {
        var (code, message) = ReadProviderError(ex.Error);
        _logger.LogWarning("Mindbody answered HTTP {Status} for {Method} {Path}: {Code} {Message}",
            (int)ex.StatusCode, ex.Method, ex.RequestUri?.AbsolutePath, code, message);

        var status = (int)ex.StatusCode;
        var reason = string.IsNullOrWhiteSpace(message) ? $"The studio refused the request ({code ?? status.ToString()})."
            : $"The studio refused the request: {message}";

        if (status >= 500)
        {
            return isWrite
                ? new MindbodyUnknownOutcomeException("The studio failed while handling the request.", ex)
                : StudioException.Unavailable("The studio system is temporarily unavailable.", ex);
        }
        return status switch
        {
            401 or 403 => StudioException.Unavailable("The studio system rejected the app's credentials or permissions.", ex),
            429 => StudioException.Unavailable("The studio system is busy; try again shortly.", ex),
            404 => new StudioException(404, reason, ex),
            409 => new StudioException(409, reason, ex),
            _ => new StudioException(422, reason, ex),
        };
    }

    /// <summary>Reads Mindbody's own error code and message from an error body; never throws.</summary>
    public static (string? Code, string? Message) ReadProviderError(RawError raw)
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

    /// <summary>
    /// Reads every page of a paged list, up to maxPages. When the cap is hit before the list ends,
    /// Truncated is true so the caller can say the answer is partial.
    /// </summary>
    public async Task<(List<T> Items, bool Truncated)> ReadAllPagesAsync<T>(
        Func<string, RequestOptions, int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch,
        int maxPages, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < maxPages; page++)
        {
            var currentOffset = offset;
            var (items, pagination) = await ReadAsync(
                (token, options, c) => fetch(token, options, currentOffset, PageSize, c), ct);

            var count = items?.Count ?? 0;
            if (items is not null)
                all.AddRange(items);
            if (count == 0)
                return (all, false);

            offset += count;
            var total = pagination?.TotalResults;
            if (total is not null ? offset >= total : count < PageSize)
                return (all, false);
        }
        return (all, true);
    }
}
