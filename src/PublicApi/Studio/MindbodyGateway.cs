using System;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What one SDK call needs: the client, the site, the staff token and the per-call options.</summary>
public sealed record MindbodyContext(MindbodyPublicApiClient Client, string SiteId, string Authorization,
    RequestOptions Options, CancellationToken Ct);

/// <summary>
/// The one place that turns SDK failures into <see cref="StudioException"/>s (4xx with a reason for what the
/// app cannot do, 5xx for studio-side trouble) and that bounds a whole request with a single deadline.
/// </summary>
public sealed class MindbodyGateway
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly StaffTokenService _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        StaffTokenService tokens, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _tokens = tokens;
        _logger = logger;
    }

    /// <summary>Starts a request-scoped call set; every SDK call made through it shares one deadline.</summary>
    public MindbodyCall Begin(CancellationToken requestAborted) => new(this, requestAborted);

    public sealed class MindbodyCall : IDisposable
    {
        private readonly MindbodyGateway _gw;
        private readonly CancellationToken _outer;
        private readonly CancellationTokenSource _cts;

        internal MindbodyCall(MindbodyGateway gw, CancellationToken outer)
        {
            _gw = gw;
            _outer = outer;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
            _cts.CancelAfter(Budget);
        }

        public CancellationToken Token => _cts.Token;

        /// <summary>A read: SDK retries stay on; a rejected staff token is replaced once.</summary>
        public Task<T> ReadAsync<T>(Func<MindbodyContext, Task<T>> call) => RunAsync(call, write: false);

        /// <summary>A write: never resent by the SDK; the app owns write retries.</summary>
        public Task<T> WriteAsync<T>(Func<MindbodyContext, Task<T>> call) => RunAsync(call, write: true);

        private async Task<T> RunAsync<T>(Func<MindbodyContext, Task<T>> call, bool write)
        {
            var settings = _gw._settings.CurrentValue;
            var options = write ? new RequestOptions { MaxRetries = 0 } : new RequestOptions();
            for (var attempt = 0; ; attempt++)
            {
                string token;
                try
                {
                    token = await _gw._tokens.GetAsync(_cts.Token);
                }
                catch (OperationCanceledException) when (!_outer.IsCancellationRequested)
                {
                    throw new StudioException(504, "The studio system did not answer in time.");
                }

                try
                {
                    return await call(new MindbodyContext(_gw._client, settings.SiteId!, token, options, _cts.Token));
                }
                catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    // Our staff token was rejected, so nothing was done. Replace it and send once more.
                    _gw._tokens.Invalidate(token);
                }
                catch (Exception ex)
                {
                    throw _gw.Translate(ex, write, _outer);
                }
            }
        }

        public void Dispose() => _cts.Dispose();
    }

    private Exception Translate(Exception ex, bool write, CancellationToken outer)
    {
        switch (ex)
        {
            case StudioException:
                return ex;
            case OperationCanceledException when outer.IsCancellationRequested:
                return ex;
            case OperationCanceledException:
            case SdkTimeoutException:
                _logger.LogWarning("Studio call timed out ({Type})", ex.GetType().Name);
                return new StudioException(504, "The studio system did not answer in time.", write, ex);
            case SdkConnectionException:
                _logger.LogWarning("Studio call could not complete ({Type})", ex.GetType().Name);
                return new StudioException(502, "The studio system could not be reached.", write, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio API credentials are missing or unusable");
                return new StudioException(503, "The studio system is temporarily unavailable.", false, ex);
            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, ReadMessage(api.Error), api, write);
            case ApiException api:
                return FromStatus(api.StatusCode, null, api, write);
            default:
                _logger.LogError(ex, "Unexpected failure calling the studio system");
                return new StudioException(502, "The studio system returned an unexpected answer.", write, ex);
        }
    }

    private StudioException FromStatus(HttpStatusCode status, string? providerMessage, ApiException ex, bool write)
    {
        var code = (int)status;
        _logger.LogWarning("Studio system answered {Status} on {Method} {Path}: {Reason}", code, ex.Method,
            ex.RequestUri?.AbsolutePath, providerMessage);

        if (ex is ResponseDeserializationException && code is >= 200 and < 300)
        {
            // The studio acted, but its answer cannot be read.
            return new StudioException(502, "The studio system returned an answer that could not be read.", write, ex);
        }

        var reason = string.IsNullOrWhiteSpace(providerMessage) ? "The studio system refused the request." : providerMessage;
        return code switch
        {
            400 => new StudioException(400, reason, false, ex),
            401 or 403 => new StudioException(503, "The studio system is temporarily unavailable.", false, ex),
            404 => new StudioException(404, reason, false, ex),
            409 => new StudioException(409, reason, false, ex),
            429 => new StudioException(503, "The studio system is busy; try again shortly.", write, ex),
            >= 400 and < 500 => new StudioException(422, reason, false, ex),
            _ => new StudioException(502, "The studio system failed to process the request.", write, ex),
        };
    }

    private static string? ReadMessage(RawError raw)
    {
        try
        {
            var node = JsonNode.Parse(raw.ReadAsString());
            return node?["Error"]?["Message"]?.GetValue<string>();
        }
        catch
        {
            return null;
        }
    }
}
