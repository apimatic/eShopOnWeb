using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place where Maxio SDK failures become <see cref="BillingException"/>s:
/// 404 -> 404, 4xx other -> the Maxio refusal (422 stays 422), 401/403/429 -> our fault (502/503),
/// 5xx / transport -> 502, timeout -> 504, unreadable body -> 502. Also caps concurrent Maxio calls (4 per site).
/// </summary>
public sealed class MaxioCaller
{
    private static readonly SemaphoreSlim Gate = new(4, 4);
    private readonly ILogger<MaxioCaller> _logger;

    public MaxioCaller(ILogger<MaxioCaller> logger)
    {
        _logger = logger;
    }

    public async Task<T> Run<T>(string operation, Func<Task<T>> call, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            return await call();
        }
        catch (ApiException<CreateProductError> ex) { throw Map(operation, ex, Typed(ex.Error)); }
        catch (ApiException<CreateProductFamilyError> ex) { throw Map(operation, ex, Typed(ex.Error)); }
        catch (ApiException<CreateProductCurrencyPricesError> ex) { throw Map(operation, ex, Typed(ex.Error)); }
        catch (ApiException<UpdateProductCurrencyPricesError> ex) { throw Map(operation, ex, Typed(ex.Error)); }
        catch (ApiException<CreateCustomerError> ex) { throw Map(operation, ex, Typed(ex.Error)); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Map(operation, ex, Typed(ex.Error)); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Map(operation, ex, Typed(ex.Error)); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Map(operation, ex, Typed(ex.Error)); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Map(operation, ex, Typed(ex.Error)); }
        catch (ApiException<CancelSubscriptionError> ex) { throw Map(operation, ex, Typed(ex.Error)); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Map(operation, ex, Typed(ex.Error)); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Map(operation, ex, Typed(ex.Error)); }
        catch (ApiException<RawError> ex) { throw Map(operation, ex, Raw(ex.Error)); }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} returned an unreadable body (HTTP {Status})", operation, (int)ex.StatusCode);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} timed out", operation);
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} unreachable", operation);
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: credentials missing or not applicable", operation);
            throw new BillingException(502, "The billing system is not available.", ex);
        }
        finally
        {
            Gate.Release();
        }
    }

    private BillingException Map(string operation, ApiException ex, string detail)
    {
        var status = (int)ex.StatusCode;
        if (status >= 500)
            _logger.LogError("Maxio {Operation} failed with HTTP {Status}: {Detail}", operation, status, detail);
        else
            _logger.LogWarning("Maxio {Operation} refused with HTTP {Status}: {Detail}", operation, status, detail);

        return status switch
        {
            401 or 403 => new BillingException(502, "The billing system is not available.", ex),
            429 => new BillingException(503, "The billing system is busy; try again shortly.", ex),
            404 => new BillingException(404, "Not found in the billing system.", ex),
            >= 400 and < 500 => new BillingException(status == 400 ? 422 : status,
                string.IsNullOrWhiteSpace(detail) ? $"The billing system refused the request (HTTP {status})." : detail, ex),
            _ => new BillingException(502, "The billing system failed to process the request.", ex)
        };
    }

    private static string Raw(RawError e)
    {
        var s = e.ReadAsString();
        return s.Length > 500 ? s[..500] : s;
    }

    private static string List(ErrorListResponseModel m) => string.Join("; ", m.Errors);

    private static string Typed(ApiError e)
    {
        // Typed 422 bodies are read by the per-operation accessors below; anything else is the raw body.
        return e switch
        {
            CreateProductError x => x.TryGetErrorListResponseModel(out var m) ? List(m) : RawOf(x),
            CreateProductFamilyError x => x.TryGetErrorListResponseModel(out var m) ? List(m) : RawOf(x),
            CreateCustomerError x => x.TryGetCustomerErrorResponseModel(out var m) ? "Customer data was refused by the billing system." : RawOf(x),
            CreateSubscriptionError x => x.TryGetErrorListResponseModel(out var m) ? List(m) : RawOf(x),
            UpdateSubscriptionError x => x.TryGetErrorListResponseModel(out var m) ? List(m) : RawOf(x),
            PauseSubscriptionError x => x.TryGetErrorListResponseModel(out var m) ? List(m) : RawOf(x),
            ResumeSubscriptionError x => x.TryGetErrorListResponseModel(out var m) ? List(m) : RawOf(x),
            ReactivateSubscriptionError x => x.TryGetErrorListResponseModel(out var m) ? List(m) : RawOf(x),
            MigrateSubscriptionProductError x => x.TryGetErrorListResponseModel(out var m) ? List(m) : RawOf(x),
            CreateProductCurrencyPricesError x => x.TryGetErrorArrayMapResponseModel(out var m) ? MapText(m) : RawOf(x),
            UpdateProductCurrencyPricesError x => x.TryGetErrorArrayMapResponseModel(out var m) ? MapText(m) : RawOf(x),
            CancelSubscriptionError x => x.TryGetNoContent(out _) ? "Not found in the billing system." : RawOf(x),
            _ => RawOf(e)
        };
    }

    private static string MapText(ErrorArrayMapResponseModel m)
    {
        if (m.Errors is null) return "";
        var parts = m.Errors.Select(kv =>
        {
            var v = kv.Value.ValueKind == System.Text.Json.JsonValueKind.Array
                ? string.Join(" ", kv.Value.EnumerateArray().Select(x => x.ToString()).Distinct())
                : kv.Value.ToString();
            return $"{kv.Key}: {v}";
        });
        return string.Join("; ", parts);
    }

    private static string RawOf(ApiError e) => e.TryGetRawError(out var r) ? Raw(r) : "";
}
