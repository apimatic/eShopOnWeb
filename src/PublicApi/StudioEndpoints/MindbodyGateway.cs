using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place Mindbody calls go through: it attaches the staff token, retries once on a refused token,
/// and turns every SDK failure into a <see cref="StudioException"/> (one ladder, one mapping).
/// </summary>
public sealed class MindbodyGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        SiteId = settings.Value.SiteId;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    public Task<T> ReadAsync<T>(Func<string, Task<T>> call, CancellationToken ct) => ExecuteAsync(call, write: false, ct);

    public Task<T> WriteAsync<T>(Func<string, Task<T>> call, CancellationToken ct) => ExecuteAsync(call, write: true, ct);

    /// <summary>A read the studio answers to the API key alone (it refuses a site-bound staff token here).</summary>
    public async Task<T> ReadPublicAsync<T>(Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
        {
            throw Translate(ex, write: false);
        }
    }

    private async Task<T> ExecuteAsync<T>(Func<string, Task<T>> call, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException ex) when (attempt == 0 && (ex.StatusCode == HttpStatusCode.Unauthorized
                                                          || (!write && ex.StatusCode == HttpStatusCode.Forbidden)))
            {
                // The token was refused (revoked or expired early): nothing was processed, take a fresh one.
                _logger.LogWarning("Studio refused the staff token ({Status}); re-issuing", (int)ex.StatusCode);
                await _tokens.InvalidateAsync(token, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                throw Translate(ex, write);
            }
        }
    }

    private StudioException Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                if ((int)rde.StatusCode is >= 200 and < 300)
                {
                    return write
                        ? new StudioOutcomeUnknownException("The studio's answer could not be read.", ex)
                        : new StudioException(502, "The studio's answer could not be read.", "studio_bad_response", ex);
                }
                return FromStatus((int)rde.StatusCode, null, ex);
            case ApiException<RawError> raw:
                return FromStatus((int)raw.StatusCode, raw.Error.ReadAsString(), ex);
            case ApiException api:
                return FromStatus((int)api.StatusCode, null, ex);
            case SdkTimeoutException:
                return write
                    ? new StudioOutcomeUnknownException("The studio did not answer in time.", ex)
                    : new StudioException(504, "The studio did not answer in time.", "studio_timeout", ex);
            case SdkConnectionException:
                return write
                    ? new StudioOutcomeUnknownException("The studio could not be reached.", ex)
                    : new StudioException(502, "The studio could not be reached.", "studio_unavailable", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials could not be applied");
                return new StudioException(502, "The studio rejected the application's credentials.", "studio_credentials_rejected", ex);
            default:
                _logger.LogError(ex, "Unexpected studio failure");
                return new StudioException(502, "The studio is unavailable.", "studio_unavailable", ex);
        }
    }

    private StudioException FromStatus(int status, string? body, Exception inner)
    {
        var (message, code) = ReadError(body);
        _logger.LogWarning("Studio answered {Status} (code {Code})", status, code ?? "-");

        if (status is 401 or 403)
        {
            return new StudioException(502, "The studio refused the application's credentials or permissions.", "studio_credentials_rejected", inner);
        }

        if (status is 408 or 429)
        {
            return new StudioException(503, "The studio is busy, try again shortly.", "studio_busy", inner);
        }

        if (status is >= 400 and < 500)
        {
            return new StudioException(422, message ?? "The studio refused the request.", code ?? "studio_refused", inner);
        }

        return new StudioException(502, "The studio is unavailable.", "studio_unavailable", inner);
    }

    private static (string? message, string? code) ReadError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Error", out var error)
                && error.ValueKind == JsonValueKind.Object)
            {
                var message = error.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                var code = error.TryGetProperty("Code", out var c) ? c.ToString() : null;
                return (message, code);
            }
        }
        catch (JsonException)
        {
        }

        return (body.Length > 300 ? body[..300] : body, null);
    }
}
