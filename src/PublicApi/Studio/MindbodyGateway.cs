using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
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
/// The one place every Mindbody call goes through: supplies the site id and the staff token,
/// re-issues a rejected token once, walks pages, and turns every SDK failure into a
/// <see cref="StudioException"/> (a 4xx with a reason).
/// </summary>
public sealed class MindbodyGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 50;

    private readonly StaffTokenProvider _tokens;
    private readonly IOptions<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.Value.SiteId!;

    /// <summary>Runs one SDK call with the staff token. A rejected token (401) is renewed and the call repeated once.</summary>
    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetTokenAsync(ct);
        try
        {
            try
            {
                return await call(token, ct);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                _logger.LogWarning("Mindbody rejected the staff token; issuing a new one");
                _tokens.Invalidate(token);
                token = await _tokens.GetTokenAsync(ct);
                return await call(token, ct);
            }
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    /// <summary>Reads every page (bounded). <c>Truncated</c> says the walk stopped at the cap.</summary>
    public async Task<(List<TItem> Items, bool Truncated)> PageAllAsync<TPage, TItem>(
        Func<string, int, int, CancellationToken, Task<TPage>> fetch,
        Func<TPage, IReadOnlyList<TItem>?> items,
        Func<TPage, PaginationResponse?> pagination,
        CancellationToken ct)
    {
        var all = new List<TItem>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var o = offset;
            var response = await CallAsync((t, c) => fetch(t, o, PageSize, c), ct);
            var batch = items(response);
            var count = batch?.Count ?? 0;
            if (batch != null) all.AddRange(batch);
            offset += count;

            var total = pagination(response)?.TotalResults;
            if (count == 0 || (total.HasValue && offset >= total.Value))
                return (all, false);
        }
        return (all, true);
    }

    private StudioException Translate(SdkException ex)
    {
        switch (ex)
        {
            case SdkTimeoutException:
            case SdkConnectionException:
                _logger.LogWarning("Mindbody did not answer: {Error}", ex.GetType().Name);
                return new StudioException(424, "studio_unreachable",
                    "The studio system did not answer in time.", outcomeUnknown: true, inner: ex);

            case ResponseDeserializationException rd:
                _logger.LogWarning("Mindbody answered HTTP {Status} with an unreadable body", (int)rd.StatusCode);
                if ((int)rd.StatusCode is >= 200 and < 300)
                    return new StudioException(424, "studio_unreadable",
                        "The studio system answered with something this app could not read.", outcomeUnknown: true, inner: ex);
                return MapStatus(rd.StatusCode, null, null, ex);

            case ApiException<RawError> api:
                var (code, message) = ReadError(api.Error);
                _logger.LogWarning("Mindbody refused: HTTP {Status} code {Code}", (int)api.StatusCode, code);
                return MapStatus(api.StatusCode, code, message, ex);

            case ApiException api:
                return MapStatus(api.StatusCode, null, null, ex);

            default:
                _logger.LogError("Mindbody call failed: {Error}", ex.GetType().Name);
                return new StudioException(424, "studio_unavailable", "The studio system is not available right now.", false, ex);
        }
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            var body = raw.ReadAsJson<ApiErrorResponseModel>();
            return (body?.Error?.Code, body?.Error?.Message);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static StudioException MapStatus(HttpStatusCode status, string? code, string? message, Exception inner)
    {
        var n = (int)status;
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio system refused the request." : message!;

        if (string.Equals(code, "ClassRequiresPayment", StringComparison.OrdinalIgnoreCase))
            return new StudioException(402, "payment_required", reason, false, inner);
        if (n == 401 || n == 403 || n == 408 || n == 429 || n >= 500)
            return new StudioException(424, "studio_unavailable", "The studio system is not available right now.", false, inner);
        if (n == 404)
            return new StudioException(404, "studio_not_found", reason, false, inner);
        if (n == 409)
            return new StudioException(409, "studio_conflict", reason, false, inner);
        return new StudioException(422, "studio_refused", reason, false, inner);
    }
}
