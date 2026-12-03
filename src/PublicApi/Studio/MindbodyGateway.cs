using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The single place where Mindbody is called: supplies the staff token, sends once more when the token was
/// rejected, and turns every failure into a <see cref="StudioException"/> with a 4xx status and a reason.
/// </summary>
public sealed class MindbodyGateway
{
    /// <summary>Writes are never resent by the SDK: the application owns duplicate protection.</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptionsMonitor<MindbodyOptions> options, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _options = options;
        _logger = logger;
    }

    public string SiteId => _options.CurrentValue.SiteId!;

    public async Task<T> CallAsync<T>(string operation, Func<MindbodyPublicApiClient, string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(_client, token, ct);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // Mindbody did not process the call: the token was refused. Drop it and send once more.
                _logger.LogWarning("Mindbody {Operation} refused the staff token; re-issuing", operation);
                _tokens.Invalidate(token);
            }
            catch (SdkException ex)
            {
                throw Translate(operation, ex);
            }
        }
    }

    private StudioException Translate(string operation, SdkException ex)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                {
                    var status = (int)api.StatusCode;
                    string? code = null;
                    string? message = null;
                    try
                    {
                        var body = api.Error.ReadAsJson<ApiErrorResponseModel>();
                        code = body?.Error?.Code;
                        message = body?.Error?.Message;
                    }
                    catch (Exception)
                    {
                        // not JSON; keep the status only
                    }

                    _logger.LogWarning("Mindbody {Operation} answered HTTP {Status} code {Code}: {Message}", operation, status, code, message);
                    var reason = string.IsNullOrWhiteSpace(message) ? $"The studio refused the request (HTTP {status})." : message!;
                    if (status == 404)
                    {
                        return new StudioException(404, reason, ex);
                    }

                    if (status is >= 400 and < 500 and not 401 and not 403 and not 408 and not 425 and not 429)
                    {
                        var conflict = status == 409
                            || reason.Contains("full", StringComparison.OrdinalIgnoreCase)
                            || reason.Contains("already", StringComparison.OrdinalIgnoreCase);
                        return new StudioException(conflict ? 409 : 422, reason, ex);
                    }

                    // Our credentials, permissions, quota or Mindbody itself: not something the caller can fix.
                    return new StudioException(424, "The studio could not process the request right now.", ex)
                    {
                        OutcomeUnknown = status >= 500 || status is 408 or 425 or 429,
                    };
                }
            case ResponseDeserializationException de:
                _logger.LogError(de, "Mindbody {Operation} returned a body that could not be read (HTTP {Status})", operation, (int)de.StatusCode);
                return new StudioException(424, "The studio returned an answer that could not be processed.", ex)
                {
                    OutcomeUnknown = (int)de.StatusCode < 400 || (int)de.StatusCode >= 500,
                };
            case ApiException:
                return new StudioException(424, "The studio could not process the request right now.", ex) { OutcomeUnknown = true };
            case SdkTimeoutException:
                _logger.LogWarning("Mindbody {Operation} timed out", operation);
                return new StudioException(424, "The studio did not answer in time.", ex) { OutcomeUnknown = true };
            case SdkConnectionException:
                _logger.LogWarning(ex, "Mindbody {Operation} connection failed", operation);
                return new StudioException(424, "The studio could not be reached.", ex) { OutcomeUnknown = true };
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody {Operation}: API key unavailable", operation);
                return new StudioException(424, "The studio integration is not configured.", ex);
            default:
                return new StudioException(424, "The studio could not process the request right now.", ex) { OutcomeUnknown = true };
        }
    }
}
