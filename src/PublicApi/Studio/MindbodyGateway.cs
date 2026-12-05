using System;
using System.Collections.Generic;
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

/// <summary>
/// The one place SDK calls are made: supplies the staff token, re-issues it once on a 401, and turns every
/// SDK failure into <see cref="StudioException"/> (a 4xx) or <see cref="UnknownOutcomeException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _logger = logger;
        SiteId = settings.Value.SiteId!;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    public Task<T> ReadAsync<T>(Func<string, Task<T>> call, CancellationToken ct) => RunAsync(call, false, ct);

    public Task<T> WriteAsync<T>(Func<string, Task<T>> call, CancellationToken ct) => RunAsync(call, true, ct);

    private async Task<T> RunAsync<T>(Func<string, Task<T>> call, bool write, CancellationToken ct)
    {
        try
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 401)
            {
                // The staff token was refused (expired or revoked): re-issue once and send again.
                _logger.LogWarning("Staff token refused by the studio; re-issuing once.");
                var fresh = await _tokens.RefreshAsync(token, ct);
                return await call(fresh);
            }
        }
        catch (StudioException) { throw; }
        catch (UnknownOutcomeException) { throw; }
        catch (ApiException<RawError> ex)
        {
            var status = (int)ex.StatusCode;
            var (code, message) = ReadBody(ex.Error);
            _logger.LogWarning("Studio refused a call: HTTP {Status} {Code}", status, code);
            if (status >= 500)
            {
                if (write) throw new UnknownOutcomeException(ex);
                throw new StudioException(424, "The studio system is unavailable.", ex);
            }
            throw new ProviderRefusalException(CallerStatus(status), status, code, message, ex);
        }
        catch (ApiException<IssueTokenError> ex)
        {
            _logger.LogError("Staff login refused by the studio: HTTP {Status}", (int)ex.StatusCode);
            throw new StudioException(424, "The studio login configured for this app was refused.", ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Unreadable studio response (HTTP {Status})", (int)ex.StatusCode);
            if (write && (int)ex.StatusCode is >= 200 and < 300) throw new UnknownOutcomeException(ex);
            throw new StudioException(424, "The studio sent a response that could not be processed.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Studio unreachable or timed out");
            if (write) throw new UnknownOutcomeException(ex);
            throw new StudioException(424, "The studio system did not answer in time.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Studio credentials missing or unusable");
            throw new StudioException(424, "The studio credentials of this app are not usable.", ex);
        }
    }

    // Our credentials / quota are not the caller's fault, but the contract is a 4xx whenever we can't act.
    private static int CallerStatus(int providerStatus) =>
        providerStatus is 401 or 403 or 429 ? 424 : providerStatus;

    private static (string? Code, string Message) ReadBody(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var code = error.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var message = error.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message!);
            }
        }
        catch (JsonException) { }
        return (null, "The studio refused the request.");
    }

    /// <summary>Walks every page of a list read, up to <paramref name="maxPages"/>; reports whether it stopped short.</summary>
    public static async Task<(List<T> Items, int? Total, bool Truncated)> PageAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, int maxPages = 10, int limit = 100)
    {
        var all = new List<T>();
        int? total = null;
        for (var page = 0; page < maxPages; page++)
        {
            var (items, t) = await fetch(limit, all.Count);
            total = t ?? total;
            if (items is null || items.Count == 0) return (all, total, false);
            all.AddRange(items);
            if (total is not null && all.Count >= total) return (all, total, false);
            if (total is null && items.Count < limit) return (all, total, false);
        }
        return (all, total, true);
    }
}
