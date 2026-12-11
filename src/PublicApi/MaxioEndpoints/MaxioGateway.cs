using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// The one place SDK calls are made and SDK failures are turned into <see cref="MaxioProblemException"/>s.
/// Every failure kind maps the same way everywhere.
/// </summary>
public class MaxioGateway
{
    // Maxio allows at most 4 concurrent calls per site.
    private static readonly SemaphoreSlim Concurrency = new(4);

    public MaxioAdvancedBillingClient Client { get; }
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    /// <summary>A read (or a write without its own error type): Case B, the error body is a RawError.</summary>
    public async Task<T> Read<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await Guarded(call, ct);
        }
        catch (MaxioUnknownOutcomeException ex)
        {
            throw new MaxioProblemException(504, "The billing system did not answer in time. Try again.", ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw Translate((int)ex.StatusCode, Text(ex.Error), ex);
        }
    }

    /// <summary>A read on an operation that has a typed error (Case A).</summary>
    public async Task<T> Read<T, TError>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
        where TError : ApiError
    {
        try
        {
            return await Guarded(call, ct);
        }
        catch (MaxioUnknownOutcomeException ex)
        {
            throw new MaxioProblemException(504, "The billing system did not answer in time. Try again.", ex);
        }
        catch (ApiException<TError> ex)
        {
            throw Translate((int)ex.StatusCode, Detail(ex.Error), ex);
        }
    }

    /// <summary>
    /// A write. When the connection fails after Maxio may have acted, <paramref name="reconcile"/> re-reads the
    /// provider's state; it returns the result when the write did land, otherwise null.
    /// </summary>
    public async Task<T> Write<T, TError>(Func<CancellationToken, Task<T>> call, Func<CancellationToken, Task<T?>> reconcile, CancellationToken ct)
        where TError : ApiError
        where T : class
    {
        try
        {
            return await Read<T, TError>(call, ct);
        }
        catch (MaxioProblemException ex) when (ex.InnerException is MaxioUnknownOutcomeException)
        {
            T? found = null;
            try
            {
                found = await reconcile(ct);
            }
            catch (Exception rex) when (rex is MaxioProblemException)
            {
                _logger.LogWarning(rex, "Could not reconcile an unknown Maxio write outcome");
            }

            if (found != null)
            {
                _logger.LogWarning("Maxio write outcome was unknown and the re-read shows it was applied");
                return found;
            }

            throw new MaxioProblemException(504,
                "The billing system did not confirm the change and it could not be verified. Check the current state before trying again.", ex);
        }
    }

    private async Task<T> Guarded<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        await Concurrency.WaitAsync(ct);
        try
        {
            return await call(ct);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio answered with a body that could not be read (HTTP {Status})", (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
            {
                throw new MaxioUnknownOutcomeException(ex);
            }

            throw Translate((int)ex.StatusCode, "the billing system rejected the request", ex);
        }
        catch (SdkConnectionException ex)
        {
            // Covers SdkTimeoutException too.
            _logger.LogError(ex, "Maxio could not be reached");
            throw new MaxioUnknownOutcomeException(ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied");
            throw new MaxioProblemException(502, "The billing system is unavailable.", ex);
        }
        finally
        {
            Concurrency.Release();
        }
    }

    private MaxioProblemException Translate(int status, string detail, Exception ex)
    {
        if (status is 401 or 403)
        {
            _logger.LogError(ex, "Maxio refused our credentials (HTTP {Status})", status);
            return new MaxioProblemException(502, "The billing system is unavailable.", ex);
        }

        if (status == 429)
        {
            _logger.LogWarning("Maxio rate limit reached");
            return new MaxioProblemException(503, "The billing system is busy. Try again shortly.", ex);
        }

        if (status is 404 or 422 or 400 or 409)
        {
            _logger.LogWarning("Maxio answered {Status}: {Detail}", status, detail);
            return new MaxioProblemException(status, detail, ex);
        }

        _logger.LogError(ex, "Maxio answered {Status}: {Detail}", status, detail);
        return new MaxioProblemException(502, "The billing system could not process the request.", ex);
    }

    private static string Text(RawError raw)
    {
        string text;
        try
        {
            text = raw.ReadAsString();
        }
        catch (Exception)
        {
            text = string.Empty;
        }

        return Shorten(string.IsNullOrWhiteSpace(text) ? $"HTTP {(int)raw.StatusCode}" : text);
    }

    private static string Shorten(string text) => text.Length > 500 ? text[..500] : text;

    private static string Join(ErrorListResponse1 list) => string.Join("; ", list.Errors);

    private static string Detail(ApiError error)
    {
        switch (error)
        {
            case CreateCustomerError e when e.TryGetCustomerErrorResponse1(out var body):
                return Shorten(JsonSerializer.Serialize(body));
            case CreateSubscriptionError e when e.TryGetErrorListResponse1(out var body):
                return Join(body);
            case UpdateSubscriptionError e when e.TryGetErrorListResponse1(out var body):
                return Join(body);
            case PauseSubscriptionError e when e.TryGetErrorListResponse1(out var body):
                return Join(body);
            case ResumeSubscriptionError e when e.TryGetErrorListResponse1(out var body):
                return Join(body);
            case ReactivateSubscriptionError e when e.TryGetErrorListResponse1(out var body):
                return Join(body);
            case MigrateSubscriptionProductError e when e.TryGetErrorListResponse1(out var body):
                return Join(body);
            case CreateProductError e when e.TryGetErrorListResponse1(out var body):
                return Join(body);
            case CreateProductFamilyError e when e.TryGetErrorListResponse1(out var body):
                return Join(body);
            case CancelSubscriptionError e when e.TryGetCancelSubscriptionErrorResponse(out var body):
                return body.TryGetErrorListResponse1(out var list) ? Join(list) : Shorten(JsonSerializer.Serialize(body));
            case CreateProductCurrencyPricesError e when e.TryGetErrorArrayMapResponse1(out var body):
                return Shorten(JsonSerializer.Serialize(body));
            case UpdateProductCurrencyPricesError e when e.TryGetErrorArrayMapResponse1(out var body):
                return Shorten(JsonSerializer.Serialize(body));
        }

        return error.TryGetRawError(out var raw) ? Text(raw) : "The billing system rejected the request.";
    }
}
