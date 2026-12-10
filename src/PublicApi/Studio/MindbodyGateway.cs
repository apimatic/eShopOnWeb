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
using MindbodyPublicApi.Errors;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The app cannot carry out the request; answered with this status and message as the reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public StudioException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

/// <summary>A write was sent and Mindbody may or may not have acted on it. The caller must settle it by re-reading.</summary>
public sealed class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(int status, string message, Exception? inner = null) : base(status, message, inner) { }
}

public static class MindbodyErrors
{
    public static Exception Translate(string operation, Exception ex, CancellationToken ct, ILogger log)
    {
        switch (ex)
        {
            case StudioException:
                return ex;
            case ApiException<RawError> raw:
                return FromStatus(operation, raw.StatusCode, Reason(raw.Error.ReadAsString()), raw, log);
            case ApiException<IssueTokenError> issue:
                log.LogError("{Operation} refused with {Status}", operation, (int)issue.StatusCode);
                return new StudioException(502, "The studio service refused our credentials.", ex);
            case ResponseDeserializationException de:
                // 2xx with an unreadable body: the write may have happened. Otherwise only the detail was lost.
                if ((int)de.StatusCode is >= 200 and < 300)
                    return new StudioUnknownOutcomeException(502, "The studio service answered with a response we could not read.", ex);
                return FromStatus(operation, de.StatusCode, null, de, log);
            case ApiException api:
                return FromStatus(operation, api.StatusCode, null, api, log);
            case SdkTimeoutException:
                log.LogWarning("{Operation} timed out", operation);
                return new StudioUnknownOutcomeException(504, "The studio service did not answer in time.", ex);
            case SdkConnectionException:
                log.LogWarning("{Operation} could not reach the studio service", operation);
                return new StudioUnknownOutcomeException(502, "The studio service could not be reached.", ex);
            case AuthSchemeException:
                log.LogError("{Operation}: the Mindbody API key is missing or unusable", operation);
                return new StudioException(502, "The studio service is not configured correctly.", ex);
            case OperationCanceledException:
                return new StudioUnknownOutcomeException(504, "The request took too long.", ex);
            default:
                return ex;
        }
    }

    private static Exception FromStatus(string operation, HttpStatusCode status, string? reason, Exception inner, ILogger log)
    {
        var code = (int)status;
        log.LogWarning("{Operation} answered {Status}", operation, code);
        if (code is 401 or 403)
            return new StudioException(502, "The studio service refused our credentials.", inner);
        if (code == 429)
            return new StudioException(503, "The studio service is busy, try again shortly.", inner);
        if (code >= 500 || code == 408)
            return new StudioUnknownOutcomeException(502, "The studio service had a problem.", inner);
        return new StudioException(code is >= 400 and < 500 ? code : 400, reason ?? "The studio service rejected the request.", inner);
    }

    private static string? Reason(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object &&
                err.TryGetProperty("Message", out var msg) && msg.ValueKind == JsonValueKind.String)
            {
                var m = msg.GetString();
                if (!string.IsNullOrWhiteSpace(m)) return m;
            }
        }
        catch (JsonException) { }
        return null;
    }
}

/// <summary>Every Mindbody call goes through here: staff token, one 401 retry, one error ladder.</summary>
public sealed class MindbodyGateway
{
    public const int PAGE_SIZE = 100;
    public const int MAX_PAGES = 50;

    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _logger = logger;
        SiteId = settings.Value.SiteId!;
    }

    public async Task<T> CallAsync<T>(string operation, Func<string, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string? token = null;
            try
            {
                token = await _tokens.GetAsync(ct);
                return await call(token);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && token is not null)
            {
                _logger.LogWarning("{Operation} was refused with 401; issuing a new staff token", operation);
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || ct.IsCancellationRequested)
            {
                var translated = MindbodyErrors.Translate(operation, ex, ct, _logger);
                if (ReferenceEquals(translated, ex)) throw;
                throw translated;
            }
        }
    }

    /// <summary>Walks Limit/Offset pages. <c>Complete</c> is false when the page ceiling cut the read short.</summary>
    public async Task<(List<TItem> Items, bool Complete)> PageAsync<TPage, TItem>(
        Func<int, int, Task<TPage>> fetch, Func<TPage, IReadOnlyList<TItem>?> items, Func<TPage, int?> total)
    {
        var all = new List<TItem>();
        var offset = 0;
        for (var page = 0; page < MAX_PAGES; page++)
        {
            var response = await fetch(offset, PAGE_SIZE);
            var batch = items(response);
            var count = batch?.Count ?? 0;
            if (batch is not null) all.AddRange(batch);
            offset += count;
            var t = total(response);
            if (count == 0 || (t is not null && offset >= t) || (t is null && count < PAGE_SIZE))
                return (all, true);
        }
        return (all, false);
    }
}
