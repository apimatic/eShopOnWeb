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

public record PagedResult<T>(List<T> Items, int? Total, bool Partial);

/// <summary>
/// The single place SDK calls are made. It attaches the staff token, bounds the whole request,
/// and turns every SDK failure into a <see cref="StudioException"/> with a caller-safe reason.
/// </summary>
public class MindbodyGateway
{
    /// <summary>Budget for everything one endpoint call does.</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(20);

    /// <summary>Writes are never resent by the SDK: the app settles an unknown outcome itself.</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        SiteId = settings.Value.SiteId;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    public async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MindbodyUnknownOutcomeException("The studio did not answer in time.");
        }
    }

    /// <summary>
    /// Runs one SDK call with the staff token. A 401 re-issues the token and sends the call once more
    /// (a 401 means Mindbody did nothing).
    /// </summary>
    public async Task<T> CallAsync<T>(string operation, Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string token;
            try
            {
                token = await _tokens.GetTokenAsync(ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not obtain a Mindbody staff token for {Operation}", operation);
                throw new StudioException(502, "The studio is unavailable.", ex);
            }

            try
            {
                return await call(token, ct);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _logger.LogWarning("{Operation}: Mindbody refused the staff token, re-issuing", operation);
                _tokens.Invalidate(token);
            }
            catch (ApiException<RawError> ex)
            {
                throw Refused(operation, ex.StatusCode, ex.Error.ReadAsString(), ex);
            }
            catch (ResponseDeserializationException ex)
            {
                if ((int)ex.StatusCode is >= 200 and < 300)
                {
                    _logger.LogError(ex, "{Operation}: unreadable success response", operation);
                    throw new MindbodyUnknownOutcomeException("The studio sent a response that could not be read.", ex);
                }
                throw Refused(operation, ex.StatusCode, null, ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(ex, "{Operation}: connection to Mindbody failed", operation);
                throw new MindbodyUnknownOutcomeException("The studio could not be reached.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "{Operation}: Mindbody credentials are not usable", operation);
                throw new StudioException(502, "The studio is unavailable.", ex);
            }
            catch (ApiException ex)
            {
                throw Refused(operation, ex.StatusCode, null, ex);
            }
        }
    }

    private StudioException Refused(string operation, HttpStatusCode status, string? body, Exception inner)
    {
        string? code = null, message = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    if (error.TryGetProperty("Code", out var c)) code = c.ToString();
                    if (error.TryGetProperty("Message", out var m)) message = m.GetString();
                }
            }
            catch (JsonException)
            {
                // not JSON (a gateway page): keep the status only
            }
        }

        var statusCode = (int)status;
        _logger.LogWarning("{Operation}: Mindbody answered {Status} code={Code}", operation, statusCode, code);

        // 5xx means the provider may have acted on a write.
        if (statusCode >= 500)
            return new MindbodyUnknownOutcomeException("The studio could not process the request right now.", inner);

        return new MindbodyRefusedException(statusCode, code,
            string.IsNullOrWhiteSpace(message) ? $"The studio refused the request ({statusCode})." : message!, inner);
    }

    /// <summary>
    /// Reads pages of a list (limit/offset), up to <paramref name="maxPages"/>.
    /// <c>Partial</c> is true when the cap stopped the walk before the provider's total was reached.
    /// </summary>
    public async Task<PagedResult<T>> ReadPagesAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> readPage, int maxPages, CancellationToken ct)
    {
        const int limit = 100;
        var all = new List<T>();
        int? total = null;
        for (var page = 0; page < maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var offset = page * limit;
            var (items, pageTotal) = await readPage(limit, offset);
            total = pageTotal ?? total;
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            if (count == 0 || (total is not null ? offset + count >= total : count < limit))
                return new PagedResult<T>(all, total, false);
        }
        return new PagedResult<T>(all, total, true);
    }
}
