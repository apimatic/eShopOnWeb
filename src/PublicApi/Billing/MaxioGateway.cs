using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place that fronts the Maxio SDK: total time budget, concurrency cap, collection-method lookup and
/// the translation of every SDK failure into a <see cref="BillingException"/> (4xx with a reason, or 5xx).
/// Singleton.
/// </summary>
public sealed class MaxioGateway
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    // Maxio allows a handful of concurrent calls per site.
    private readonly SemaphoreSlim _slots = new(4, 4);
    private readonly ILogger<MaxioGateway> _logger;
    private CollectionMethod? _collectionMethod;

    public MaxioAdvancedBillingClient Client { get; }
    public Converge Converge { get; }

    /// <summary>Writes are never resent by the SDK; recovery is owned by <see cref="Converge"/>.</summary>
    public static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public MaxioGateway(MaxioAdvancedBillingClient client, Converge converge, ILogger<MaxioGateway> logger)
    {
        Client = client;
        Converge = converge;
        _logger = logger;
    }

    /// <summary>
    /// Runs <paramref name="call"/> inside the call budget. A read also stops when the caller hangs up;
    /// a write runs on the budget alone so a hang-up never cuts a write Maxio may already be carrying out.
    /// </summary>
    public async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, CancellationToken requestAborted, bool write = false)
    {
        using var cts = write
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            await _slots.WaitAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested || write)
        {
            throw new BillingException(504, "Billing is busy, try again.");
        }

        try
        {
            return await call(cts.Token);
        }
        catch (BillingException)
        {
            throw;
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
        catch (OperationCanceledException ex) when (!requestAborted.IsCancellationRequested || write)
        {
            _logger.LogError(ex, "Maxio call exceeded its budget");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>Null when Maxio answers 404 (a real, readable "no such record").</summary>
    public static async Task<T?> OrNull<T>(Func<Task<T>> call) where T : class
    {
        try
        {
            return await call();
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Chosen from the site: relationship-invoicing sites take remittance, statement sites take invoice.</summary>
    public async Task<CollectionMethod> GetCollectionMethod(CancellationToken ct)
    {
        if (_collectionMethod is { } cached) return cached;
        var site = (await Client.Sites.ReadSite(cancellationToken: ct)).Site;
        var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        _collectionMethod = method;
        return method;
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var reason = Describe(ex);
        _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Reason}", status, ex.Method, ex.RequestUri, reason);

        if (ex is ResponseDeserializationException || status >= 500)
            return new BillingException(502, "The billing system returned an unusable answer.", ex);
        return status switch
        {
            401 or 403 => new BillingException(502, "The billing system is not available.", ex),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", ex),
            404 => new BillingException(404, reason, ex),
            400 or 409 or 422 => new BillingException(status, reason, ex),
            _ => new BillingException(422, reason, ex),
        };
    }

    private static string Describe(ApiException ex)
    {
        string? text = ex switch
        {
            ApiException<RawError> e => Safe(() => e.Error.ReadAsString()),
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<MigrateSubscriptionProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var b)
                ? (b.TryGetErrorListResponse1(out var l) ? Join(l.Errors) : b.TryGetSingleErrorResponse1(out var s) ? s.Error : null)
                : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) ? Join(b.Errors) : null,
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var b) ? Safe(() => JsonSerializer.Serialize(b)) : null,
            _ => null,
        };

        if (string.IsNullOrWhiteSpace(text)) text = $"the billing system refused the request (HTTP {(int)ex.StatusCode})";
        return text.Length > 500 ? text[..500] : text;
    }

    private static string? Join(IEnumerable<string>? errors) => errors is null ? null : string.Join("; ", errors);

    private static string? Join(IReadOnlyDictionary<string, JsonElement>? errors) =>
        errors is null ? null : string.Join("; ", errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    private static string? Safe(Func<string?> f)
    {
        try { return f(); } catch (Exception) { return null; }
    }
}
