using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Owns the one long-lived Mindbody SDK client, the staff user token (re-issued before it
/// expires, so a process that runs for weeks keeps working) and the translation of SDK
/// failures into answers the API can give.
/// </summary>
public sealed class MindbodyGateway : IDisposable
{
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(10);

    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyPublicApiClient Client { get; }
    public string SiteId => _settings.CurrentValue.SiteId!;

    public MindbodyGateway(IOptionsMonitor<MindbodySettings> settings, ILoggerFactory loggerFactory)
        : this(settings, loggerFactory, null)
    {
    }

    /// <param name="handler">The transport; tests pass one to see (and fail) the requests the SDK sends.</param>
    public MindbodyGateway(IOptionsMonitor<MindbodySettings> settings, ILoggerFactory loggerFactory, HttpMessageHandler? handler)
    {
        _settings = settings;
        _logger = loggerFactory.CreateLogger<MindbodyGateway>();
        var current = settings.CurrentValue;

        _http = new HttpClient(handler ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        var options = new MindbodyPublicApiClientOptions
        {
            // asked on every request: a rotated key is picked up without a restart
            ApiKeyProvider = _ => new ValueTask<string?>(_settings.CurrentValue.ApiKey),
            Timeout = TimeSpan.FromSeconds(8),                       // per attempt
            Retry = new RetryOptions { MaxRetries = 1 },            // the SDK never resends a POST on a failure
            Logging = new LoggingOptions { LoggerFactory = loggerFactory, LogRequestBody = false },
        };
        if (!string.IsNullOrWhiteSpace(current.BaseUrl))
        {
            options.Server.Default.Production.BaseUrl = current.BaseUrl!;
        }
        Client = new MindbodyPublicApiClient(_http, options);
    }

    /// <summary>The staff token, issued on demand and re-issued shortly before it expires.</summary>
    public async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var token = _token;
        if (token != null && _tokenExpires - DateTimeOffset.UtcNow > TokenRefreshMargin) return token;

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token != null && _tokenExpires - DateTimeOffset.UtcNow > TokenRefreshMargin) return _token;
            var s = _settings.CurrentValue;
            var issued = await Client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password }
            }, cancellationToken: ct);
            if (string.IsNullOrEmpty(issued.AccessToken))
                throw new StudioException(502, "The studio service did not issue an access token.");
            _token = issued.AccessToken;
            _tokenExpires = issued.Expires ?? DateTimeOffset.UtcNow.AddHours(23);
            _logger.LogInformation("Issued a studio staff token that expires {Expires}", _tokenExpires);
            return _token;
        }
        catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void Invalidate(string token)
    {
        if (_token == token) _token = null;
    }

    /// <summary>A read: re-issues the token once when the studio rejects it.</summary>
    public async Task<T> ReadAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException ex) when (attempt == 0 && (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden))
            {
                Invalidate(token);
            }
            catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
            {
                throw Translate(ex);
            }
        }
    }

    /// <summary>A write: never resent here; a failure after the request left is an unknown outcome.</summary>
    public async Task<T> WriteAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await GetTokenAsync(ct);
        try
        {
            return await call(token);
        }
        catch (SdkConnectionException ex)    // includes SdkTimeoutException
        {
            throw new WriteOutcomeUnknownException(ex);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode >= 200 && (int)ex.StatusCode < 300)
        {
            throw new WriteOutcomeUnknownException(ex);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden)
        {
            Invalidate(token);
            throw Translate(ex);
        }
        catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    /// <summary>Walks every page of a list; IsComplete is false when the walk stopped early.</summary>
    public async Task<PagedList<T>> WalkAsync<T>(Func<string, int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> page, CancellationToken ct, int pageSize = 200, int maxPages = 200)
    {
        var all = new List<T>();
        int? total = null;
        for (var i = 0; i < maxPages; i++)
        {
            var offset = all.Count;
            var (items, t) = await ReadAsync(token => page(token, pageSize, offset), ct);
            total = t ?? total;
            if (items == null || items.Count == 0)
                return new PagedList<T>(all, total ?? all.Count, total == null || all.Count >= total);
            all.AddRange(items);
            if (total == null || all.Count >= total) return new PagedList<T>(all, total ?? all.Count, true);
        }
        return new PagedList<T>(all, total ?? all.Count, false);
    }

    /// <summary>Turns an SDK failure into an answer the caller can act on.</summary>
    public StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ApiException api:
            {
                var message = ReadMessage(api);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Studio call failed with {Status}: {Message}", status, message);
                if (status == 401 || status == 403)
                    return new StudioException(502, "The studio service refused this application's credentials or permissions.", ex);
                if (status == 409) return new StudioException(409, message, ex);
                if (status == 429) return new StudioException(503, "The studio service is busy; try again shortly.", ex);
                if (status >= 500) return new StudioException(502, "The studio service is unavailable.", ex);
                if (status >= 400) return new StudioException(422, message, ex);
                return new StudioException(502, "The studio service answered unexpectedly.", ex);
            }
            case SdkTimeoutException:
                return new StudioException(504, "The studio service did not answer in time.", ex);
            case SdkConnectionException:
                return new StudioException(502, "The studio service could not be reached.", ex);
            case AuthSchemeException:
                return new StudioException(502, "The studio service credentials are not usable.", ex);
            default:
                _logger.LogError(ex, "Unexpected studio failure");
                return new StudioException(502, "The studio service failed unexpectedly.", ex);
        }
    }

    private static string ReadMessage(ApiException api)
    {
        string? body = null;
        if (api is ApiException<RawError> raw)
        {
            try { body = raw.Error.ReadAsString(); } catch (Exception) { }
        }
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object &&
                        e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String)
                        return m.GetString()!;
                    if (doc.RootElement.TryGetProperty("Message", out var m2) && m2.ValueKind == JsonValueKind.String)
                        return m2.GetString()!;
                }
            }
            catch (JsonException) { }
        }
        return $"The studio service refused the request ({(int)api.StatusCode}).";
    }

    public void Dispose() => _http.Dispose();
}

public sealed record PagedList<T>(IReadOnlyList<T> Items, int TotalResults, bool IsComplete);
