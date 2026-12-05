using System;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Hooks;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record ProviderError(HttpStatusCode Status, string? Code, string? ReasonCode, string? Message);

/// <summary>The one place Mindbody is called from: staff token, site id, the 401/403 remedy and the failure ladder.</summary>
public class StudioGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<StudioGateway> _logger;

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptions<MindbodySettings> settings, ILogger<StudioGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        SiteId = settings.Value.SiteId!;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    /// <summary>
    /// Runs a call with the staff token. A 401/403 means the token was expired or revoked: the token is re-issued and the
    /// call is sent once more (a refused call did not act). StaffMemberNotFound is a credential problem and is not retried.
    /// </summary>
    public async Task<T> StaffAsync<T>(Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await call(token, ct);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                                                  && Read(ex).Code != "StaffMemberNotFound")
        {
            _logger.LogWarning("Mindbody refused the staff token ({Status}); re-issuing once", (int)ex.StatusCode);
            var fresh = await _tokens.GetAsync(ct, refused: token);
            return await call(fresh, ct);
        }
    }

    /// <summary>The provider's own error code/message, read defensively (a body that does not parse gives the status only).</summary>
    public static ProviderError Read(ApiException<RawError> ex)
    {
        try
        {
            var model = ex.Error.ReadAsJson<ApiErrorResponseModel>();
            return new ProviderError(ex.StatusCode, model?.Error?.Code, model?.Error?.ReasonCode, model?.Error?.Message);
        }
        catch (Exception)
        {
            return new ProviderError(ex.StatusCode, null, null, null);
        }
    }

    /// <summary>Failure ladder: one mapping from failure kind to the answer the caller gets.</summary>
    public StudioException Translate(Exception ex, string correlation)
    {
        switch (ex)
        {
            case StudioException s:
                return s;
            case ApiException<RawError> api:
                var p = Read(api);
                _logger.LogWarning("Mindbody refused: {Status} Code={Code} Reason={Reason} Message={Message} Correlation={Correlation}",
                    (int)p.Status, p.Code, p.ReasonCode, p.Message, correlation);
                var reason = string.IsNullOrWhiteSpace(p.Message) ? $"The studio refused the request ({(int)p.Status})." : p.Message!;
                return (int)p.Status switch
                {
                    401 or 403 or 429 => new StudioException(503, "The studio service is temporarily unavailable.", ex),
                    400 => new StudioException(400, reason, ex),
                    402 => new StudioException(402, reason, ex),
                    404 => new StudioException(404, reason, ex),
                    >= 400 and < 500 => new StudioException(409, reason, ex),
                    _ => new StudioException(503, "The studio service failed to answer.", ex),
                };
            case ResponseDeserializationException de:
                _logger.LogError(de, "Mindbody answered with a body that could not be processed ({Status}) Correlation={Correlation}", (int)de.StatusCode, correlation);
                return new StudioException((int)de.StatusCode is >= 400 and < 500 ? 409 : 503, "The studio service returned a response that could not be processed.", ex);
            case SdkTimeoutException:
                _logger.LogWarning(ex, "Mindbody timed out. Correlation={Correlation}", correlation);
                return new StudioException(504, "The studio service did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Mindbody unreachable. Correlation={Correlation}", correlation);
                return new StudioException(503, "The studio service is unreachable.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials missing or unusable. Correlation={Correlation}", correlation);
                return new StudioException(503, "The studio service is unavailable.", ex);
            case OperationCanceledException:
                return new StudioException(504, "The request took too long.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure talking to the studio. Correlation={Correlation}", correlation);
                return new StudioException(500, "Unexpected error.", ex);
        }
    }

    /// <summary>True for a failure after which the write may still have landed.</summary>
    public static bool IsUnknownOutcome(Exception ex) =>
        ex is SdkConnectionException or SdkTimeoutException
        || ex is ApiException<RawError> { StatusCode: >= HttpStatusCode.InternalServerError }
        || ex is ResponseDeserializationException { StatusCode: >= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices };

    public static bool IsClientRefusal(Exception ex) =>
        ex is ApiException<RawError> { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError };
}

/// <summary>
/// Mindbody prints site-local wall-clock date-times, usually with no offset at all. The SDK turns those into a
/// <see cref="DateTimeOffset"/> using whatever the server's own zone is, so the instant it hands back cannot be trusted:
/// only the printed digits can. This reads the offset label (if any) of the raw body of one call so the digits can be recovered.
/// </summary>
public sealed partial class OffsetCapture
{
    [GeneratedRegex(@"""(?:StartDateTime|EndDateTime|BookableEndDateTime)""\s*:\s*""[^""]*?(Z|[+-]\d\d:\d\d)?""")]
    private static partial Regex LabelRegex();

    /// <summary>The offset label the studio printed after its date-times; null when it printed none.</summary>
    public TimeSpan? Label { get; private set; }

    public RequestOptions Options => new()
    {
        Hooks =
        [
            SdkHook.OnResponse(async (res, _, ct) =>
            {
                if (res.Content is null) return;
                await res.Content.LoadIntoBufferAsync();           // buffered: the SDK still reads the body afterwards
                var body = await res.Content.ReadAsStringAsync(ct);
                var m = LabelRegex().Match(body);
                if (!m.Success || !m.Groups[1].Success) return;
                var label = m.Groups[1].Value;
                Label = label == "Z" ? TimeSpan.Zero : TimeSpan.Parse(label.TrimStart('+'));
            }),
        ],
    };
}
