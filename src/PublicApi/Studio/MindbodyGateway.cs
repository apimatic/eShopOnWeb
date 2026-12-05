using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place SDK failures become this app's failure kinds:
/// <see cref="ProviderRefusedException"/> (provider 4xx), <see cref="ProviderUnknownException"/> (no usable answer),
/// <see cref="StudioFailure"/> (our own configuration is broken). A staff-token refusal is remedied here: the token is
/// re-issued and the call sent once more.
/// </summary>
public class MindbodyGateway
{
    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(StaffTokenProvider tokens, ILogger<MindbodyGateway> logger)
    {
        _tokens = tokens;
        _logger = logger;
    }

    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await TranslateAsync(() => operation(token, ct));
            }
            catch (ProviderRefusedException refused) when (attempt == 0
                && (refused.StatusCode == HttpStatusCode.Unauthorized || refused.StatusCode == HttpStatusCode.Forbidden))
            {
                // REFUSAL REMEDY R1: the staff token may have reached the end of its life.
                _tokens.Invalidate(token);
            }
        }
    }

    public async Task<T> TranslateAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw Classify(ex, ex.Error);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode >= 400 && (int)ex.StatusCode < 500)
                throw new ProviderRefusedException(ex.StatusCode, null, null, null, ex);
            _logger.LogError(ex, "Mindbody returned an unreadable response ({Status})", (int)ex.StatusCode);
            throw new ProviderUnknownException("unreadable response", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Mindbody credentials are missing or could not be applied");
            throw StudioFailure.Unavailable("The studio is temporarily unavailable, try again later.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError("Mindbody did not answer within {Timeout}", ex.Timeout);
            throw new ProviderUnknownException("timeout", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Mindbody could not be reached");
            throw new ProviderUnknownException("connection", ex);
        }
    }

    private Exception Classify(ApiException ex, RawError raw)
    {
        string? code = null, reason = null, message = null;
        try
        {
            var body = raw.ReadAsJson<ApiErrorResponseModel>();
            code = body?.Error?.Code;
            reason = body?.Error?.ReasonCode;
            message = body?.Error?.Message;
        }
        catch (JsonException)
        {
            // not the provider's uniform error body (a gateway answered): keep the status only
        }

        if ((int)ex.StatusCode >= 500)
        {
            _logger.LogError("Mindbody answered {Status} {Code}", (int)ex.StatusCode, code);
            return new ProviderUnknownException($"provider {(int)ex.StatusCode}", ex);
        }

        _logger.LogWarning("Mindbody refused: {Status} Code={Code} ReasonCode={ReasonCode}", (int)ex.StatusCode, code, reason);
        return new ProviderRefusedException(ex.StatusCode, code, reason, message, ex);
    }
}
