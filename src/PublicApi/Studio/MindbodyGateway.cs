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
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place Mindbody calls go through: supplies the site id and staff token, translates every SDK failure into a
/// <see cref="StudioException"/> (4xx with a reason) and tells writes whose outcome is unknown apart from refusals.
/// </summary>
public class MindbodyGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyPublicApiClient Api { get; }
    public string SiteId { get; }

    public MindbodyGateway(MindbodyPublicApiClient api, StaffTokenProvider tokens, IOptions<MindbodyOptions> options,
        ILogger<MindbodyGateway> logger)
    {
        Api = api;
        _tokens = tokens;
        _logger = logger;
        SiteId = options.Value.SiteId!;
    }

    /// <summary>A read, called with the site id and the staff token.</summary>
    public Task<T> ReadAsync<T>(Func<string, string, Task<T>> call, CancellationToken ct) => ExecuteAsync(call, false, ct);

    /// <summary>A write: a connection failure after the request may have been sent is an unknown outcome.</summary>
    public Task<T> WriteAsync<T>(Func<string, string, Task<T>> call, CancellationToken ct) => ExecuteAsync(call, true, ct);

    /// <summary>A call that must go out without a staff token (GetSites).</summary>
    public async Task<T> AnonymousAsync<T>(Func<RequestOptions, Task<T>> call)
    {
        var noAuth = new RequestOptions { Headers = [new HeaderParam("authorization", (string?)null)] };
        try
        {
            return await call(noAuth);
        }
        catch (Exception ex) when (ex is not StudioException)
        {
            throw Translate(ex, false, "anonymous call");
        }
    }

    private async Task<T> ExecuteAsync<T>(Func<string, string, Task<T>> call, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(SiteId, token);
            }
            catch (ApiException ex) when (attempt == 0
                                          && ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                                          && ex is not ResponseDeserializationException)
            {
                // The staff token was rejected: Mindbody did not process the request. Re-issue once and send again.
                _logger.LogWarning("Mindbody rejected the staff token (HTTP {Status}); re-issuing", (int)ex.StatusCode);
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(ex, write, call.Method.Name);
            }
        }
    }

    private StudioException Translate(Exception ex, bool write, string what)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                {
                    var status = (int)api.StatusCode;
                    var (code, message) = ReadError(api.Error);
                    _logger.LogWarning("Mindbody refused {Call}: HTTP {Status} code {Code}: {Message}", what, status, code, message);
                    if (status is 401 or 403)
                        return new StudioException(424, "studio_auth", "The studio rejected the application's credentials.", code, ex);
                    if (status == 429)
                        return new StudioException(424, "studio_busy", "The studio is busy; try again shortly.", code, ex);
                    if (status >= 500)
                        return new StudioException(424, "studio_unavailable", "The studio had a problem; try again shortly.", code, ex);
                    return new StudioException(409, "studio_refused",
                        string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message, code, ex);
                }
            case ResponseDeserializationException de:
                _logger.LogError(de, "Mindbody answered {Call} with an unreadable body (HTTP {Status})", what, (int)de.StatusCode);
                if (write && (int)de.StatusCode is >= 200 and < 300)
                    return new StudioUnknownOutcomeException("The studio's answer could not be read.", ex);
                return new StudioException(424, "studio_unreadable", "The studio's answer could not be processed.", null, ex);
            case ApiException other:
                return new StudioException(424, "studio_unavailable", $"The studio answered with HTTP {(int)other.StatusCode}.", null, ex);
            case SdkTimeoutException:
                _logger.LogWarning("Mindbody did not answer {Call} in time", what);
                return write
                    ? new StudioUnknownOutcomeException("The studio did not answer in time.", ex)
                    : new StudioException(424, "studio_timeout", "The studio did not answer in time.", null, ex);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Mindbody connection failed for {Call}", what);
                return write
                    ? new StudioUnknownOutcomeException("The connection to the studio failed.", ex)
                    : new StudioException(424, "studio_unreachable", "The studio could not be reached.", null, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody API key is not usable");
                return new StudioException(424, "studio_auth", "The studio API key is not usable.", null, ex);
            case OperationCanceledException:
                return write
                    ? new StudioUnknownOutcomeException("The request ran out of time.", ex)
                    : new StudioException(424, "studio_timeout", "The request ran out of time.", null, ex);
            case SdkException:
                return new StudioException(424, "studio_unavailable", "The studio could not be used right now.", null, ex);
            default:
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw();
                throw ex;
        }
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            var body = raw.ReadAsJson<ApiErrorResponseModel>();
            return (body?.Error?.Code, body?.Error?.Message);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}
