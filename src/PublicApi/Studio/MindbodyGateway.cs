using System;
using System.Collections.Generic;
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
/// The one boundary in front of every SDK call: supplies <c>SiteId</c> and the staff token (the request
/// records default them to a wrong site and nothing), bounds the whole call with a budget, re-issues the
/// token once on a refused token, and turns every SDK failure into one of three app exceptions.
/// </summary>
public sealed class MindbodyGateway
{
    /// <summary>Total budget one studio request may spend on Mindbody calls.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyPublicApiClient Client { get; }

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        StaffTokenProvider tokens, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _settings = settings;
        _tokens = tokens;
        _logger = logger;
    }

    public string SiteId => _settings.CurrentValue.SiteId!;

    public static CancellationTokenSource StartBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    /// <summary>Runs a read. The SDK may retry it.</summary>
    public Task<T> ReadAsync<T>(Func<string, string, RequestOptions?, Task<T>> call, CancellationToken ct)
        => RunAsync(call, null, ct);

    /// <summary>
    /// Runs a write with SDK retries off. The caller owns settling an unknown outcome: a
    /// <see cref="MindbodyUnavailableException"/> from here means the write may have landed.
    /// </summary>
    public Task<T> WriteAsync<T>(Func<string, string, RequestOptions?, Task<T>> call, CancellationToken ct)
        => RunAsync(call, WriteOptions, ct);

    private async Task<T> RunAsync<T>(Func<string, string, RequestOptions?, Task<T>> call, RequestOptions? options,
        CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(SiteId, token, options);
            }
            catch (ApiException ex) when (attempt == 0 && IsTokenRefusal(ex))
            {
                // The staff token was refused (expired or revoked): nothing was processed. Drop it and retry once.
                _logger.LogWarning("Mindbody refused the staff token (HTTP {Status}); re-issuing", (int)ex.StatusCode);
                _tokens.Invalidate(token);
            }
            catch (ApiException ex)
            {
                throw Translate(ex);
            }
            catch (SdkException ex)
            {
                if (ex is AuthSchemeException)
                    _logger.LogError("The Mindbody API key is missing or could not be applied");
                else
                    _logger.LogWarning("Mindbody call failed without a usable answer: {Kind}", ex.GetType().Name);
                throw new MindbodyUnavailableException("The studio system is unavailable.", ex);
            }
        }
    }

    private static bool IsTokenRefusal(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        if (status == 401) return true;
        if (status != 403) return false;
        var (_, code) = ReadError(ex);
        // A 403 that names a permission is a refusal of the operation, not of the token.
        return code is not null
               && (code.Contains("Token", StringComparison.OrdinalIgnoreCase)
                   || code.Contains("Expired", StringComparison.OrdinalIgnoreCase));
    }

    private StudioException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        if (ex is ResponseDeserializationException || status >= 500 || status is 408 or 425 or 429)
        {
            _logger.LogWarning("Mindbody answered {Status} ({Kind})", status, ex.GetType().Name);
            return new MindbodyUnavailableException("The studio system could not process the request right now.", ex);
        }

        var (message, code) = ReadError(ex);
        _logger.LogInformation("Mindbody refused the request: HTTP {Status}, code {Code}", status, code);
        return new MindbodyRefusedException(status, message ?? "The studio system refused the request.", code, ex);
    }

    /// <summary>Reads Mindbody's <c>Error.Message</c> / <c>Error.Code</c>; branch on the code, never the message.</summary>
    public static (string? Message, string? Code) ReadError(ApiException ex)
    {
        if (ex is ApiException<RawError> raw)
            return ParseBody(SafeRead(raw.Error));
        return (null, null);
    }

    private static string? SafeRead(RawError error)
    {
        try { return error.ReadAsString(); } catch (Exception) { return null; }
    }

    private static (string? Message, string? Code) ParseBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
            {
                var m = err.TryGetProperty("Message", out var mm) && mm.ValueKind == JsonValueKind.String ? mm.GetString() : null;
                var c = err.TryGetProperty("Code", out var cc) && cc.ValueKind == JsonValueKind.String ? cc.GetString() : null;
                return (m, c);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }

    /// <summary>Walks a Limit/Offset list by hand. A result cut short by the page cap is reported, never silent.</summary>
    public static async Task<(List<T> Items, bool Truncated, int NextOffset)> PageAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Page, int? Total)>> fetch, int pageSize, int maxPages, CancellationToken ct)
    {
        var items = new List<T>();
        var offset = 0;
        for (var page = 0; page < maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var (batch, total) = await fetch(pageSize, offset);
            var count = batch?.Count ?? 0;
            if (count == 0) return (items, false, offset);
            items.AddRange(batch!);
            offset += count;
            if (total is int t && offset >= t) return (items, false, offset);
            if (total is null && count < pageSize) return (items, false, offset);
        }
        return (items, true, offset);
    }

    /// <summary>Like <see cref="PageAsync{T}"/> but a cut-short read fails: used where a partial set must not be trusted.</summary>
    public static async Task<List<T>> PageCompleteAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Page, int? Total)>> fetch, int pageSize, int maxPages, CancellationToken ct)
    {
        var (items, truncated, _) = await PageAsync(fetch, pageSize, maxPages, ct);
        if (truncated)
            throw new MindbodyUnavailableException("The studio data is too large to read completely right now.");
        return items;
    }
}
