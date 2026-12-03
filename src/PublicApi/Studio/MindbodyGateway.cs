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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that calls the Mindbody SDK. It owns the staff user token (one cached token,
/// single-flight issue, reissued shortly before it expires, replayed once after a rejection),
/// the call budgets, and the translation of every SDK failure into <see cref="StudioException"/>
/// (or <see cref="UnknownOutcomeException"/> for a write whose outcome is not known).
/// </summary>
public sealed record MindbodyClients(MindbodyPublicApiClient Reads, MindbodyPublicApiClient Writes);

public sealed class MindbodyGateway
{
    public static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(25);
    public static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(5);
    public const int PageSize = 100;

    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyClients clients, IOptionsMonitor<MindbodySettings> settings,
        ILogger<MindbodyGateway> logger, TimeProvider time)
    {
        Client = clients.Reads;
        WriteClient = clients.Writes;
        _settings = settings;
        _logger = logger;
        _time = time;
    }

    /// <summary>For reads: the SDK may resend them.</summary>
    public MindbodyPublicApiClient Client { get; }

    /// <summary>For writes: the SDK never resends them; a dropped connection is settled by re-reading the studio.</summary>
    public MindbodyPublicApiClient WriteClient { get; }

    /// <summary>The site id every request record must carry (their default is the sandbox id).</summary>
    public string SiteId => _settings.CurrentValue.SiteId!.Trim();

    public Task<T> ReadAsync<T>(string operation, bool needsToken, Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
        => RunAsync(operation, needsToken, write: false, call, ct);

    /// <summary>Runs a write under a server-side budget that the caller's disconnect does not cancel.</summary>
    public Task<T> WriteAsync<T>(string operation, Func<string, CancellationToken, Task<T>> call)
        => RunAsync(operation, true, write: true, call, CancellationToken.None);

    /// <summary>Reads every page (hand-paged); never returns a silently cut list.</summary>
    public async Task<List<TItem>> ReadAllAsync<TItem>(string operation, bool needsToken, int maxPages,
        Func<string, int, int, CancellationToken, Task<(IReadOnlyList<TItem>? Items, int? Total)>> page, CancellationToken ct)
    {
        var all = new List<TItem>();
        var offset = 0;
        for (var i = 0; i < maxPages; i++)
        {
            var o = offset;
            var (items, total) = await ReadAsync(operation, needsToken, (tok, c) => page(tok, PageSize, o, c), ct);
            var count = items?.Count ?? 0;
            if (count > 0) all.AddRange(items!);
            offset += count;
            if (count == 0 || (total.HasValue && offset >= total.Value) || (!total.HasValue && count < PageSize))
                return all;
        }
        throw StudioException.Dependency("studio_incomplete", "The studio answer was too large to read completely.");
    }

    private async Task<T> RunAsync<T>(string operation, bool needsToken, bool write,
        Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(write ? WriteBudget : ReadBudget);

        for (var attempt = 0; ; attempt++)
        {
            var token = "";
            try
            {
                if (needsToken) token = await GetTokenAsync(attempt > 0, cts.Token);
                return await call(token, cts.Token);
            }
            catch (StudioException)
            {
                throw;
            }
            catch (ApiException ex) when (needsToken && attempt == 0 && (int)ex.StatusCode is 401 or 403)
            {
                // the token was refused before anything was done: forget it, issue a new one and replay once
                _logger.LogWarning("Mindbody {Operation} refused the staff token ({Status}); reissuing", operation, (int)ex.StatusCode);
                if (_token == token) _token = null;
            }
            catch (Exception ex)
            {
                throw Translate(operation, write, ex, ct);
            }
        }
    }

    private Exception Translate(string operation, bool write, Exception ex, CancellationToken requestAborted)
    {
        switch (ex)
        {
            case OperationCanceledException when requestAborted.IsCancellationRequested:
                return ex; // the caller went away: not a provider failure
            case ApiException<RawError> api:
            {
                var (code, message) = ReadProviderError(api.Error);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Mindbody {Operation} answered {Status} code={Code}", operation, status, code);
                if (status is 401 or 403)
                    return StudioException.Dependency("studio_credentials_rejected", "The studio refused this application's credentials.", ex);
                if (status == 429)
                    return StudioException.Dependency("studio_rate_limited", "The studio is busy; try again shortly.", ex);
                if (status >= 500)
                    return write
                        ? new UnknownOutcomeException(operation, ex)
                        : StudioException.Dependency("studio_unavailable", "The studio did not answer correctly.", ex);
                return new StudioException(status == 400 ? 400 : 409, "studio_rejected",
                    string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message, ex);
            }
            case ApiException api: // typed error bodies and ResponseDeserializationException
            {
                var status = (int)api.StatusCode;
                _logger.LogWarning("Mindbody {Operation} answered {Status} ({Kind})", operation, status, api.GetType().Name);
                if (status is 401 or 403)
                    return StudioException.Dependency("studio_credentials_rejected", "The studio refused this application's credentials.", ex);
                if (write && (status is >= 200 and < 300 || status >= 500))
                    return new UnknownOutcomeException(operation, ex);
                return StudioException.Dependency("studio_unavailable", "The studio answered in a way this application cannot read.", ex);
            }
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody {Operation}: credentials are not usable", operation);
                return StudioException.Dependency("studio_credentials_rejected", "The studio credentials are not usable.", ex);
            case SdkConnectionException: // includes SdkTimeoutException
            case OperationCanceledException:
                _logger.LogWarning("Mindbody {Operation}: no usable answer ({Kind})", operation, ex.GetType().Name);
                return write
                    ? new UnknownOutcomeException(operation, ex)
                    : StudioException.Dependency("studio_unavailable", "The studio did not answer in time.", ex);
            default:
                _logger.LogError(ex, "Mindbody {Operation} failed unexpectedly", operation);
                return write
                    ? new UnknownOutcomeException(operation, ex)
                    : StudioException.Dependency("studio_unavailable", "The studio call failed.", ex);
        }
    }

    private static (string? Code, string? Message) ReadProviderError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var code = e.TryGetProperty("Code", out var c) ? c.ToString() : null;
                var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException)
        {
            // not JSON (a gateway page, say): no detail
        }
        return (null, null);
    }

    private async Task<string> GetTokenAsync(bool force, CancellationToken ct)
    {
        var seen = _token;
        if (!force && seen != null && _tokenExpires - _time.GetUtcNow() > TokenRefreshMargin) return seen;

        await _tokenLock.WaitAsync(ct);
        try
        {
            // single flight: someone may have issued a fresh token while we waited
            if (_token != null && _tokenExpires - _time.GetUtcNow() > TokenRefreshMargin && _token != seen)
                return _token;
            if (_token != null && !force && _tokenExpires - _time.GetUtcNow() > TokenRefreshMargin)
                return _token;

            var s = _settings.CurrentValue;
            try
            {
                var response = await Client.UserToken.IssueToken(new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = SiteId,
                    Body = new MindbodyPublicApi.Models.IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);
                if (string.IsNullOrWhiteSpace(response.AccessToken))
                    throw StudioException.Dependency("studio_credentials_rejected", "The studio did not issue a staff token.");
                _token = response.AccessToken;
                _tokenExpires = response.Expires ?? _time.GetUtcNow().AddHours(1);
                _logger.LogInformation("Mindbody staff token issued (expires {Expires:u})", _tokenExpires);
                return _token;
            }
            catch (ApiException ex)
            {
                _logger.LogError("Mindbody staff token refused ({Status})", (int)ex.StatusCode);
                throw StudioException.Dependency("studio_credentials_rejected", "The studio refused this application's staff login.", ex);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }
}
