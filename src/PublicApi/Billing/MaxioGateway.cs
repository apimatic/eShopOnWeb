using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The outcome of re-reading Maxio after a write whose connection failed.</summary>
public readonly record struct Settled<T>(SettledKind Kind, T? Value)
{
    public static Settled<T> Applied(T value) => new(SettledKind.Applied, value);
    public static Settled<T> NotApplied() => new(SettledKind.NotApplied, default);
    public static Settled<T> Unknown() => new(SettledKind.Unknown, default);
}

public enum SettledKind { Applied, NotApplied, Unknown }

/// <summary>
/// The one place SDK failures become the app's own answers (status + reason), and where every call gets one total budget.
/// </summary>
public class MaxioGateway
{
    /// <summary>Total budget for one endpoint call, shared by every SDK call it makes (find, remedy, re-read).</summary>
    public static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(30);

    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    private CancellationToken _requestAborted;
    private CancellationTokenSource? _budget;

    /// <summary>
    /// Starts the call budget for this request: the returned token is cancelled when the caller goes away or 30 s pass.
    /// Every SDK call the endpoint makes uses it, so find-or-create, remedy and re-read share one budget.
    /// </summary>
    public CancellationToken Begin(CancellationToken requestAborted)
    {
        _requestAborted = requestAborted;
        _budget?.Dispose();
        _budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        _budget.CancelAfter(CallBudget);
        return _budget.Token;
    }

    /// <summary>Runs a read, turning every SDK failure into a <see cref="BillingException"/>.</summary>
    public async Task<T> Read<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (OperationCanceledException ex) when (!_requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing service did not answer in time.", ex);
        }
        catch (Exception ex) when (IsTranslatable(ex))
        {
            throw Translate(ex);
        }
    }

    /// <summary>
    /// Runs a write. A refusal becomes the app's answer; a connection failure, 5xx or exhausted budget after which Maxio
    /// may have acted is settled right here by <paramref name="settle"/> (a re-read, with its own short budget)
    /// before anything is returned.
    /// </summary>
    public async Task<T> Write<T>(Func<Task<T>> call, Func<CancellationToken, Task<Settled<T>>> settle, string what)
    {
        Exception failure;
        try
        {
            return await call();
        }
        catch (OperationCanceledException ex) when (!_requestAborted.IsCancellationRequested)
        {
            failure = ex;   // the budget ran out mid-write
        }
        catch (Exception ex) when (IsTranslatable(ex) && IsUnknownOutcome(ex))
        {
            failure = ex;
        }
        catch (Exception ex) when (IsTranslatable(ex))
        {
            throw Translate(ex);
        }

        _logger.LogWarning(failure, "Outcome of {What} unknown; re-reading Maxio", what);
        Settled<T> settled;
        using (var settleCts = CancellationTokenSource.CreateLinkedTokenSource(_requestAborted))
        {
            settleCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                settled = await settle(settleCts.Token);
            }
            catch (Exception settleEx)
            {
                _logger.LogWarning(settleEx, "Re-read after {What} failed", what);
                settled = Settled<T>.Unknown();
            }
        }

        switch (settled.Kind)
        {
            case SettledKind.Applied:
                _logger.LogWarning("{What} had landed; answering with what Maxio holds", what);
                return settled.Value!;
            case SettledKind.NotApplied:
                throw new BillingException(502, $"Maxio did not answer; {what} was not applied. You can try again.", failure);
            default:
                throw new BillingException(502, $"Maxio did not answer; whether {what} was applied is not yet known. Check before retrying.", failure)
                {
                    OutcomeUnknown = true,
                };
        }
    }

    public static bool IsTranslatable(Exception ex) =>
        ex is SdkException || ex is BillingException;

    /// <summary>The write may have landed: no usable answer, a 5xx, or a success body that could not be read.</summary>
    public static bool IsUnknownOutcome(Exception ex) => ex switch
    {
        BillingException => false,
        SdkConnectionException => true,            // includes SdkTimeoutException
        ResponseDeserializationException r => (int)r.StatusCode is >= 200 and < 300 or >= 500,
        ApiException a => (int)a.StatusCode >= 500,
        _ => false,
    };

    public static bool IsStatus(Exception ex, int status) => ex is ApiException a && (int)a.StatusCode == status;

    public static BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case BillingException b:
                return b;
            case ApiException a:
                var status = (int)a.StatusCode;
                var reason = Describe(a);
                return status switch
                {
                    404 => new BillingException(404, "Maxio does not know that record: " + reason, ex),
                    401 or 403 => new BillingException(502, "Billing service is unavailable.", ex),
                    429 => new BillingException(503, "Billing service is busy; try again shortly.", ex),
                    >= 400 and < 500 => new BillingException(422, "Maxio refused the request: " + reason, ex),
                    _ => new BillingException(502, "Billing service failed.", ex),
                };
            case SdkTimeoutException:
                return new BillingException(504, "Billing service did not answer in time.", ex);
            case SdkConnectionException:
                return new BillingException(502, "Billing service is unreachable.", ex);
            case AuthSchemeException:
                return new BillingException(502, "Billing service credentials are not usable.", ex);
            default:
                return new BillingException(502, "Billing service failed.", ex);
        }
    }

    /// <summary>The provider's own reasons where the typed error body carries them.</summary>
    public static string Describe(ApiException ex)
    {
        string? text = ex switch
        {
            ApiException<CreateProductError> e => Errs(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<CreateProductFamilyError> e => Errs(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<CreateSubscriptionError> e => Errs(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<PauseSubscriptionError> e => Errs(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<ResumeSubscriptionError> e => Errs(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<ReactivateSubscriptionError> e => Errs(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<MigrateSubscriptionProductError> e => Errs(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<UpdateSubscriptionError> e => Errs(e.Error.TryGetErrorListResponse1(out var l) ? l : null),
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var c) && c.TryGetErrorListResponse1(out var cl) ? Errs(cl) : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) ? Map(m) : null,
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var m) ? Map(m) : null,
            ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError> e => Raw(e.Error),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(text) ? $"HTTP {(int)ex.StatusCode}" : text!;
    }

    private static string? Errs(ErrorListResponse1? l) =>
        l?.Errors is { Count: > 0 } errs ? string.Join("; ", errs) : null;

    private static string? Map(ErrorArrayMapResponse1? m) =>
        m?.Errors is { Count: > 0 } d ? string.Join("; ", d.Select(kv => $"{kv.Key}: {kv.Value}")) : null;

    private static string? Raw(MaxioAdvancedBilling.Core.ErrorResponse.RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            return s is { Length: > 0 and <= 300 } ? s : null;
        }
        catch
        {
            return null;
        }
    }
}
