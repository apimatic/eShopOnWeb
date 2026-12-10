using System;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A request the studio integration cannot carry out; becomes a 4xx with a reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }
    public string Code { get; }

    public StudioException(int status, string code, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
        Code = code;
    }
}

/// <summary>
/// Holds the studio staff login token. The token lives 24 hours, so it is re-issued shortly before it
/// expires (or when Mindbody rejects it): the app keeps working for weeks without a restart.
/// </summary>
public sealed class StaffTokenProvider
{
    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StaffTokenProvider> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    public StaffTokenProvider(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, ILogger<StaffTokenProvider> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    /// <param name="rejected">The token Mindbody just rejected, if any, so concurrent callers re-issue once.</param>
    public async Task<string> GetAsync(CancellationToken ct, string? rejected = null)
    {
        var current = _token;
        if (current is not null && current != rejected && _expires - TimeSpan.FromMinutes(10) > DateTimeOffset.UtcNow)
            return current;

        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && _token != rejected && _expires - TimeSpan.FromMinutes(10) > DateTimeOffset.UtcNow)
                return _token;

            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = _settings.SiteId!,
                Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrWhiteSpace(response.AccessToken))
                throw new StudioException(424, "studio_login_failed", "The studio system did not issue a login token.");

            _token = response.AccessToken;
            _expires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(1);
            _logger.LogInformation("Studio staff token issued; expires {Expires}", _expires);
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// Settles repeats, races and dropped calls against the provider's own record: callers of one key take
/// turns, a record already there is the success, and after a refusal or dropped call the record is looked for again.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> Once<T>(string key, Func<CancellationToken, Task<T?>> find,
        Func<CancellationToken, Task<T>> write, CancellationToken ct) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            if (await find(ct) is { } done) return done;
            try
            {
                return await write(ct);
            }
            catch (Exception ex) when (ex is StudioException
                                       || ex is SdkConnectionException
                                       || ex is ApiException { StatusCode: >= (HttpStatusCode)400 and < (HttpStatusCode)500 }
                                       || ex is ResponseDeserializationException)
            {
                if (await find(ct) is { } landed) return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
            if (turn.CurrentCount == 1) _turns.TryRemove(new(key, turn));
        }
    }
}

internal static class ProviderErrors
{
    /// <summary>Reads the provider's reason from a Mindbody error body: {"Error":{"Message":..,"Code":..}}.</summary>
    public static (string Code, string Message) Read(ApiException ex)
    {
        string? body = null;
        if (ex is ApiException<MindbodyPublicApi.Core.ErrorResponse.RawError> raw)
        {
            try { body = raw.Error.ReadAsString(); } catch { /* ignore */ }
        }
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    var code = e.TryGetProperty("Code", out var c) ? c.ToString() : "provider_error";
                    var msg = e.TryGetProperty("Message", out var m) ? m.GetString() : null;
                    return (code, string.IsNullOrWhiteSpace(msg) ? "The studio system refused the request." : msg!);
                }
            }
            catch (JsonException) { /* not JSON */ }
        }
        return ("provider_error", "The studio system refused the request.");
    }
}
