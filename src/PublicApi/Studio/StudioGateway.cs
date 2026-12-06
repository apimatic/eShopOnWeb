using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place every Mindbody call goes through: total time budget, staff token (re-issued once on 401),
/// no SDK write retries, and translation of every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public class StudioGateway
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    public const int PageSize = 100;
    public const int MaxPages = 20;

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    /// <summary>An empty <c>authorization</c> header (the request records' default) is rejected as malformed; a null value sends none.</summary>
    public static readonly MindbodyPublicApi.Core.Models.HeaderParam[] NoUserToken = [new("authorization", null)];

    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<StudioGateway> _logger;

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptions<MindbodySettings> settings,
        ILogger<StudioGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        SiteId = settings.Value.SiteId!;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    /// <summary>Runs <paramref name="work"/> under one shared deadline linked to the caller's cancellation.</summary>
    public async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try { return await work(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time.");
        }
    }

    /// <summary>Call that needs no user token (public reads).</summary>
    public Task<T> PublicAsync<T>(Func<RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct)
        => TranslateAsync(() => call(new RequestOptions { MaxRetries = 1, Headers = NoUserToken }, ct), false);

    /// <summary>Call made with the staff token; a 401 re-issues the token and repeats the call once.</summary>
    public async Task<T> StaffAsync<T>(Func<string, RequestOptions, CancellationToken, Task<T>> call, CancellationToken ct, bool write = false)
    {
        var options = write ? NoRetry : new RequestOptions { MaxRetries = 1 };
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await TranslateAsync(() => call(token, options, ct), write, rethrow401: true);
        }
        catch (UnauthorizedStudioException)
        {
            _logger.LogWarning("Mindbody rejected the staff token; re-issuing and repeating the call once");
            _tokens.Invalidate(token);
            token = await _tokens.GetAsync(ct);
            return await TranslateAsync(() => call(token, options, ct), write);
        }
    }

    private sealed class UnauthorizedStudioException : Exception { }

    private async Task<T> TranslateAsync<T>(Func<Task<T>> call, bool write, bool rethrow401 = false)
    {
        try
        {
            return await call();
        }
        catch (StudioException) { throw; }
        catch (ApiException<RawError> ex)
        {
            if (rethrow401 && ex.StatusCode == HttpStatusCode.Unauthorized) throw new UnauthorizedStudioException();
            throw Map(ex.StatusCode, ex.Error.ReadAsString(), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogError("Unreadable Mindbody response (HTTP {Status})", (int)ex.StatusCode);
            throw new StudioException(HttpStatusCode.BadGateway, "The studio returned a response that could not be processed.", ex,
                outcomeUnknown: write && ok);
        }
        catch (ApiException ex)
        {
            throw Map(ex.StatusCode, "", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("Mindbody call timed out");
            throw new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time.", ex, outcomeUnknown: write);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning("Mindbody connection failure");
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio is unreachable.", ex, outcomeUnknown: write);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError("Mindbody API key missing or not applied");
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio integration is not configured correctly.", ex);
        }
    }

    private StudioException Map(HttpStatusCode status, string body, Exception inner)
    {
        var (code, message) = ReadError(body);
        _logger.LogWarning("Mindbody answered HTTP {Status} code {Code}: {Message}", (int)status, code, message);
        var n = (int)status;
        if (n is 401 or 403)
            return new StudioException(HttpStatusCode.ServiceUnavailable, "The studio rejected this service's credentials.", inner);
        if (n == 429 || n >= 500)
            return new StudioException(HttpStatusCode.ServiceUnavailable, "The studio is temporarily unavailable.", inner);
        var text = string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message;
        if (!string.IsNullOrWhiteSpace(code)) text = $"{text} ({code})";
        return new StudioException(status == HttpStatusCode.NotFound ? HttpStatusCode.NotFound : HttpStatusCode.Conflict, text, inner);
    }

    private static (string? Code, string? Message) ReadError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                string? Get(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                return (Get("Code"), Get("Message"));
            }
        }
        catch (JsonException) { }
        return (null, null);
    }

    /// <summary>Walks a hand-paged list under the page cap; reports whether the result was cut short.</summary>
    public static async Task<(List<TItem> Items, bool Truncated, int Total)> PageAllAsync<TItem>(
        Func<int, int, Task<(IReadOnlyList<TItem>? Items, int? Total)>> fetch)
    {
        var all = new List<TItem>();
        int total = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, t) = await fetch(page * PageSize, PageSize);
            if (items != null) all.AddRange(items);
            total = t ?? all.Count;
            if (items == null || items.Count == 0 || all.Count >= total) return (all, false, total);
        }
        return (all, true, total);
    }
}
