using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to the Mindbody SDK: attaches the staff token, re-issues it once when the
/// provider refuses it, and turns every SDK failure into a <see cref="StudioException"/> with a status
/// and a reason that is safe to show the caller (no SDK type names, URLs or tokens).
/// </summary>
public sealed class MindbodyGateway
{
    private readonly StaffTokenService _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenService tokens,
        IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }

    public string SiteId => _settings.CurrentValue.SiteId!;

    /// <summary>Runs one SDK operation with the staff token. <paramref name="op"/> receives the token.</summary>
    public async Task<T> Exec<T>(Func<string, CancellationToken, Task<T>> op, CancellationToken ct)
    {
        try
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await op(token, ct);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // The token may have expired or been revoked: replace it once. The refused call did nothing.
                _logger.LogWarning("Mindbody refused the staff token ({Status}); re-issuing once.", (int)ex.StatusCode);
                token = await _tokens.GetAsync(ct, rejected: token);
                return await op(token, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    private StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case StudioException s:
                return s;

            case ApiException<MindbodyPublicApi.Errors.IssueTokenError> issue:
                _logger.LogError("Mindbody refused the staff login ({Status}).", (int)issue.StatusCode);
                return new StudioException(502, "The studio rejected this application's credentials.", "StudioCredentialsRejected", ex);

            case ApiException<RawError> api:
            {
                var (code, message) = ReadError(api.Error);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Mindbody answered {Status} {Code}: {Message}", status, code, message);
                return status switch
                {
                    401 or 403 => new StudioException(502, "The studio rejected this application's credentials or permissions.", code ?? "StudioCredentialsRejected", ex),
                    404 => new StudioException(404, Reason(message, "The studio could not find it."), code, ex),
                    429 => new StudioException(503, "The studio is busy; try again shortly.", code, ex),
                    >= 500 => new StudioException(502, "The studio is unavailable; try again shortly.", code, ex),
                    _ => new StudioException(422, Reason(message, "The studio refused the request."), code, ex),
                };
            }

            case ResponseDeserializationException:
                _logger.LogError(ex, "Mindbody returned a response that could not be processed.");
                return new StudioException(502, "The studio returned a response that could not be processed.", null, ex);

            case SdkTimeoutException:
                _logger.LogWarning("Mindbody did not answer in time.");
                return new StudioException(504, "The studio did not answer in time.", null, ex);

            case SdkConnectionException:
                _logger.LogWarning("Mindbody could not be reached.");
                return new StudioException(502, "The studio could not be reached.", null, ex);

            case AuthSchemeException:
                _logger.LogError("The Mindbody API key is missing or could not be applied.");
                return new StudioException(502, "The studio rejected this application's credentials.", "StudioCredentialsRejected", ex);

            default:
                _logger.LogError(ex, "Unexpected failure calling Mindbody.");
                return new StudioException(502, "The studio request failed.", null, ex);
        }
    }

    private static string Reason(string? message, string fallback) =>
        string.IsNullOrWhiteSpace(message) ? fallback : message!;

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            var body = raw.ReadAsJson<ApiErrorResponseModel>();
            return (body?.Error?.Code, body?.Error?.Message);
        }
        catch (Exception)
        {
            return (null, null); // not JSON, or not the documented shape: keep the status only
        }
    }
}
