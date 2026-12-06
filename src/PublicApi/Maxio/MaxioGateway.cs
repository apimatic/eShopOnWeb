using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place SDK failures become <see cref="BillingException"/>s: same ladder for every call,
/// whole-call time budget, and settling of unknown write outcomes by re-reading Maxio.
/// </summary>
public class MaxioGateway
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(ILogger<MaxioGateway> logger)
    {
        _logger = logger;
    }

    /// <summary>Case A operation: <paramref name="describe"/> reads the typed error body inside the catch.</summary>
    public Task<T> RunAsync<T, TError>(string operation, Func<CancellationToken, Task<T>> call, Func<TError, string?> describe,
        CancellationToken ct, Func<CancellationToken, Task<(bool Found, T Value)>>? settle = null)
        where TError : ApiError
        => CoreAsync(operation, call,
            ex => ex is ApiException<TError> typed ? describe(typed.Error) : null,
            ct, settle);

    /// <summary>Case B operation: the error is a <see cref="RawError"/>.</summary>
    public Task<T> RunAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken ct,
        Func<CancellationToken, Task<(bool Found, T Value)>>? settle = null)
        => CoreAsync(operation, call,
            ex => ex is ApiException<RawError> raw ? Trim(SafeRead(raw.Error)) : null,
            ct, settle);

    private static string? SafeRead(RawError raw)
    {
        try { return raw.ReadAsString(); }
        catch { return null; }
    }

    private static string? Trim(string? s)
        => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 300 ? s[..300] : s);

    private async Task<T> CoreAsync<T>(string operation, Func<CancellationToken, Task<T>> call,
        Func<ApiException, string?> body, CancellationToken ct, Func<CancellationToken, Task<(bool Found, T Value)>>? settle)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(Budget);
        try
        {
            return await call(linked.Token);
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException || (int)ex.StatusCode >= 400)
        {
            var status = (int)ex.StatusCode;
            var detail = body(ex);
            _logger.LogWarning("Maxio {Operation} answered {Status}: {Detail}", operation, status, detail);
            throw Map(operation, status, detail, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // A 2xx we cannot read: the write may have landed.
            _logger.LogError(ex, "Maxio {Operation} returned an unreadable success body", operation);
            return await SettleAsync(operation, settle, ct, ex);
        }
        catch (SdkConnectionException ex) // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Maxio {Operation} failed without a usable response", operation);
            return await SettleAsync(operation, settle, ct, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied");
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio {Operation} exceeded the time budget", operation);
            return await SettleAsync(operation, settle, ct, ex);
        }
    }

    private async Task<T> SettleAsync<T>(string operation, Func<CancellationToken, Task<(bool Found, T Value)>>? settle,
        CancellationToken ct, Exception cause)
    {
        if (settle != null)
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(Budget);
                var (found, value) = await settle(linked.Token);
                if (found) return value;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Maxio {Operation}: re-read after an unknown outcome failed", operation);
            }
            throw new BillingException(504, "The billing provider did not confirm the change; its outcome is unknown, check the subscription before retrying.", cause);
        }
        throw new BillingException(502, "The billing provider is unavailable.", cause);
    }

    private static BillingException Map(string operation, int status, string? detail, Exception ex)
    {
        var reason = string.IsNullOrWhiteSpace(detail) ? $"Maxio rejected the request ({operation}, HTTP {status})." : detail;
        return status switch
        {
            404 => new BillingException(404, reason, ex),
            409 => new BillingException(409, reason, ex),
            401 or 403 => new BillingException(502, "The billing provider is unavailable.", ex),
            429 => new BillingException(503, "The billing provider is busy; try again shortly.", ex),
            >= 400 and < 500 => new BillingException(422, reason, ex),
            _ => new BillingException(502, "The billing provider is unavailable.", ex),
        };
    }
}
