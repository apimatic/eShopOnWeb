using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place Mindbody SDK calls pass through: supplies the staff token, applies the per-call limits, and turns every
/// SDK failure into a <see cref="StudioException"/> with a caller-safe reason (one ladder, same mapping everywhere).
/// </summary>
public class MindbodyGateway
{
    public static readonly TimeSpan ReadAttemptTimeout = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan WriteAttemptTimeout = TimeSpan.FromSeconds(15);

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _logger = logger;
    }

    /// <param name="call">Receives the client, the staff token and the per-call options.</param>
    /// <param name="write">Writes are POSTs: never resent by the SDK, and a lost connection leaves the outcome unknown.</param>
    public async Task<T> CallAsync<T>(Func<MindbodyPublicApiClient, string, RequestOptions, Task<T>> call, CancellationToken ct, bool write)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            var options = write
                ? new RequestOptions { MaxRetries = 0, Timeout = WriteAttemptTimeout }
                : new RequestOptions { Timeout = ReadAttemptTimeout };
            try
            {
                return await call(_client, token, options);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // Our staff token was rejected: Mindbody did not act. Replace it once and go again.
                _logger.LogWarning("Mindbody rejected the staff token; re-issuing");
                _tokens.Invalidate(token);
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex, ex.StatusCode, ex.Error);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError("Mindbody returned an unreadable body (HTTP {Status}, target {Target})", (int)ex.StatusCode, ex.TargetType.Name);
                throw new StudioException(503, "The studio system returned a response we could not process.", ex) { OutcomeUnknown = write && (int)ex.StatusCode < 300 };
            }
            catch (SdkTimeoutException ex)
            {
                _logger.LogWarning("Mindbody call timed out after {Timeout}", ex.Timeout);
                throw new StudioException(503, "The studio system did not answer in time.", ex) { OutcomeUnknown = write };
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(ex, "Mindbody connection failure");
                throw new StudioException(503, "The studio system is unreachable.", ex) { OutcomeUnknown = write };
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Mindbody API key missing or not applied");
                throw StudioException.Unavailable("The studio system is not configured correctly.", ex);
            }
        }
    }

    private StudioException Translate(ApiException ex, HttpStatusCode status, RawError raw)
    {
        string? code = null, reason = null;
        try
        {
            var body = raw.ReadAsJson<ApiErrorResponseModel>();
            code = body?.Error?.Code;
            reason = body?.Error?.Message;
        }
        catch (Exception)
        {
            // not JSON (gateway/proxy page): keep the generic reason below
        }

        var s = (int)status;
        _logger.LogInformation("Mindbody refused {Method} (HTTP {Status}, code {Code})", ex.Method, s, code);
        reason = string.IsNullOrWhiteSpace(reason) ? "The studio system could not carry out the request." : reason;
        return s switch
        {
            400 or 404 or 409 or 422 => new StudioException(s, reason, ex) { ProviderCode = code },
            401 or 403 => new StudioException(503, "The studio system refused our access; please try again later.", ex) { ProviderCode = code },
            429 => new StudioException(503, "The studio system is busy; please try again shortly.", ex) { ProviderCode = code },
            >= 400 and < 500 => new StudioException(422, reason, ex) { ProviderCode = code },
            _ => new StudioException(503, "The studio system is temporarily unavailable.", ex) { ProviderCode = code },
        };
    }
}
