using System;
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
/// The single door to Mindbody: adds the staff token, bounds the whole HTTP request with one time budget,
/// retries once with a fresh token when the token is refused, and turns every failure into a
/// <see cref="StudioException"/>. Scoped, so the budget is shared by every Mindbody call of one request.
/// </summary>
public sealed class MindbodyGateway : IDisposable
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly CancellationTokenSource _budget = new(Budget);

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        SiteId = settings.Value.SiteId!;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }

    /// <summary>The configured site id; every request record must carry it (the SDK defaults to the sandbox).</summary>
    public string SiteId { get; }

    public Task<T> ReadAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, CancellationToken ct)
        => ExecuteAsync(call, null, isWrite: false, ct);

    /// <summary>A write: the SDK never resends it; the application owns re-sending and reconciling.</summary>
    public Task<T> WriteAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, CancellationToken ct)
        => ExecuteAsync(call, NoRetry, isWrite: true, ct);

    private async Task<T> ExecuteAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call,
        RequestOptions? options, bool isWrite, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _budget.Token);
        for (var attempt = 0; ; attempt++)
        {
            string? token = null;
            try
            {
                token = await _tokens.GetAsync(linked.Token).ConfigureAwait(false);
                return await call(token, options, linked.Token).ConfigureAwait(false);
            }
            catch (ApiException ex) when (attempt == 0 && token is not null
                && (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden)
                && ex is not ResponseDeserializationException)
            {
                // The staff token was refused: nothing was applied, so fetch a new one and go again once.
                _logger.LogWarning("Mindbody refused the staff token ({Status}); issuing a new one.", (int)ex.StatusCode);
                _tokens.Invalidate(token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(ex, isWrite);
            }
        }
    }

    private StudioException Translate(Exception ex, bool isWrite)
    {
        switch (ex)
        {
            case OperationCanceledException:
                _logger.LogError("Mindbody call exceeded the {Budget} budget.", Budget);
                return new StudioException(504, "The studio did not answer in time.", isTransportFailure: true, inner: ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Mindbody call timed out.");
                return new StudioException(504, "The studio did not answer in time.", isTransportFailure: true, inner: ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Mindbody unreachable.");
                return new StudioException(502, "The studio could not be reached.", isTransportFailure: true, inner: ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials are not usable.");
                return new StudioException(502, "The studio integration is not configured correctly.", inner: ex);
            case ApiException api:
            {
                var (code, message) = ReadError(api);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Mindbody answered {Status} {Code}: {Message}", status, code, message);
                if (api is ResponseDeserializationException)
                {
                    // A 2xx whose body cannot be read means the studio acted but we cannot see the result: for a
                    // write that is an unknown outcome, settled by reading the studio back.
                    var acted = status is >= 200 and < 300;
                    return new StudioException(502, "The studio returned a response that could not be processed.", code,
                        isTransportFailure: acted && isWrite, inner: ex);
                }
                return status switch
                {
                    401 or 403 => new StudioException(502, "The studio integration is not authorised.", code, inner: ex),
                    429 => new StudioException(503, "The studio is busy, try again shortly.", code, inner: ex),
                    404 => new StudioException(404, message, code, inner: ex),
                    >= 400 and < 500 => new StudioException(isWrite ? 409 : 400, message, code, inner: ex),
                    _ => new StudioException(502, "The studio is unavailable.", code, inner: ex),
                };
            }
            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody.");
                return new StudioException(502, "The studio is unavailable.", inner: ex);
        }
    }

    private static (string? Code, string Message) ReadError(ApiException api)
    {
        string? body = (api as ApiException<RawError>)?.Error.ReadAsString();
        if (body is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("Error", out var err) && err.ValueKind == JsonValueKind.Object)
                {
                    var code = err.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    var msg = err.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    return (code, string.IsNullOrWhiteSpace(msg) ? $"The studio refused the request ({code})." : msg!);
                }
            }
            catch (JsonException)
            {
                // not JSON: fall through to the generic reason
            }
        }

        return (null, $"The studio refused the request (HTTP {(int)api.StatusCode}).");
    }

    public void Dispose() => _budget.Dispose();
}
