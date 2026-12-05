using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place Maxio SDK failures become <see cref="BillingException"/>s: bounds each call, maps statuses
/// and settles the outcome of a write whose connection failed.
/// </summary>
public class MaxioCaller
{
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(60);
    private readonly ILogger<MaxioCaller> _logger;

    public MaxioCaller(ILogger<MaxioCaller> logger)
    {
        _logger = logger;
    }

    /// <summary>Runs one Maxio call under a whole-call budget; translates every SDK failure.</summary>
    public async Task<T> CallAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(CallBudget);
        try
        {
            var result = await call(budget.Token);
            _logger.LogInformation("Maxio {Operation} succeeded", operation);
            return result;
        }
        catch (ApiException ex)
        {
            throw Translate(operation, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} timed out", operation);
            throw new BillingException(503, "Billing provider did not answer in time.", true, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} could not reach the provider", operation);
            throw new BillingException(503, "Billing provider is unreachable.", true, ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} failed: credentials missing or not applicable", operation);
            throw new BillingException(502, "Billing provider is unavailable.", false, ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogError("Maxio {Operation} exceeded its time budget", operation);
            throw new BillingException(503, "Billing provider did not answer in time.", true);
        }
    }

    /// <summary>
    /// Runs a write. When the write's outcome is unknown (the connection failed after the provider may have
    /// acted) the outcome is settled here, before returning, by <paramref name="reconcile"/>: it re-reads
    /// provider state and returns the result when the write landed, or null when it did not.
    /// </summary>
    public async Task<T> WriteAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> write,
        Func<CancellationToken, Task<T?>> reconcile,
        CancellationToken ct) where T : class
    {
        try
        {
            return await CallAsync(operation, write, ct);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            // if the re-read fails too, its BillingException (outcome still unknown) propagates
            var settled = await CallAsync(operation + " (re-read)", reconcile, ct);
            if (settled is not null)
            {
                _logger.LogWarning("Maxio {Operation}: connection failed but the write landed; settled by re-read", operation);
                return settled;
            }
            throw new BillingException(503, "Billing provider did not confirm the change; it was not applied.", false, ex);
        }
    }

    private BillingException Translate(string operation, ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var detail = Detail(ex);
        _logger.Log(status >= 500 ? LogLevel.Error : LogLevel.Warning,
            "Maxio {Operation} answered {Status}: {Detail}", operation, status, detail);

        if (status is >= 200 and < 300)
        {
            // a success whose body could not be read: the write may have landed
            return new BillingException(502, "Billing provider returned a response that could not be processed.", true, ex);
        }

        return status switch
        {
            400 => new BillingException(400, Reason("Billing provider rejected the request", detail), false, ex),
            404 => new BillingException(404, Reason("Not found at the billing provider", detail), false, ex),
            409 => new BillingException(409, Reason("Conflict at the billing provider", detail), false, ex),
            422 => new BillingException(422, Reason("Billing provider refused the request", detail), false, ex),
            // our credentials, our quota or an unmapped status: not the caller's doing
            429 => new BillingException(503, "Billing provider is temporarily unavailable.", false, ex),
            _ => new BillingException(502, "Billing provider is unavailable.", status >= 500, ex),
        };
    }

    private static string Reason(string prefix, string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? prefix + "." : prefix + ": " + detail;

    private static string? Detail(ApiException ex) => ex switch
    {
        ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l.Errors),
        ApiException<UpdateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l.Errors),
        ApiException<PauseSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l.Errors),
        ApiException<ResumeSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l.Errors),
        ApiException<ReactivateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l.Errors),
        ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l.Errors),
        ApiException<CreateProductError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l.Errors),
        ApiException<CreateProductFamilyError> e when e.Error.TryGetErrorListResponse1(out var l) => Join(l.Errors),
        ApiException<CreateProductCurrencyPricesError> e when e.Error.TryGetErrorArrayMapResponse1(out var m) => FromMap(m),
        ApiException<UpdateProductCurrencyPricesError> e when e.Error.TryGetErrorArrayMapResponse1(out var m) => FromMap(m),
        ApiException<RawError> e => SafeRaw(e.Error),
        _ => null
    };

    private static string? Join(IEnumerable<string>? errors) =>
        errors is null ? null : string.Join("; ", errors.Where(e => !string.IsNullOrWhiteSpace(e)));

    private static string? FromMap(MaxioAdvancedBilling.Models.ErrorArrayMapResponse1? m) =>
        m?.Errors is null ? null : string.Join("; ", m.Errors.Select(kv => kv.Key + ": " + kv.Value));

    private static string? SafeRaw(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            return s is { Length: > 300 } ? s[..300] : s;
        }
        catch
        {
            return null;
        }
    }
}
