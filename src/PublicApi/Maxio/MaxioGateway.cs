using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Raised when a write's connection failed: Maxio may or may not have acted.</summary>
public class MaxioUnknownOutcomeException : BillingException
{
    public MaxioUnknownOutcomeException(string message, Exception inner) : base(502, message, inner) { }
}

/// <summary>
/// The one place SDK failures become <see cref="BillingException"/>s: provider rejections the caller can
/// act on stay 4xx, our own credentials / quota / outages become 5xx, and a body that did not match its
/// model never leaks SDK type names.
/// </summary>
public class MaxioGateway
{
    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    public async Task<T> Call<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            _logger.LogError(ex, "Maxio {Operation}: unreadable body (HTTP {Status})", operation, status);
            if (status is >= 200 and < 300)
                throw new MaxioUnknownOutcomeException("The billing system answered with a response that could not be read.", ex);
            throw Translate(operation, status, null, ex);
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var message = ErrorText(ex);
            _logger.LogWarning("Maxio {Operation}: HTTP {Status} {Message}", operation, status, message);
            throw Translate(operation, status, message, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: timed out", operation);
            throw new MaxioUnknownOutcomeException("The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: connection failure", operation);
            throw new MaxioUnknownOutcomeException("The billing system could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: credentials missing or not applied", operation);
            throw new BillingException(502, "The billing system is not available.", ex);
        }
    }

    private static BillingException Translate(string operation, int status, string? message, Exception inner)
    {
        message = string.IsNullOrWhiteSpace(message) ? "The billing system refused the request." : message;
        return status switch
        {
            404 => new BillingException(404, message, inner),
            401 or 403 or 429 => new BillingException(502, "The billing system is not available.", inner),
            >= 400 and < 500 => new BillingException(422, message, inner),
            _ => new BillingException(502, "The billing system failed to process the request.", inner),
        };
    }

    private static string? ErrorText(ApiException ex)
    {
        static string Join(System.Collections.Generic.IEnumerable<string> e) => string.Join("; ", e);
        return ex switch
        {
            ApiException<RawError> r => Raw(r.Error),
            ApiException<ListProductsForProductFamilyError> e => e.Error.TryGetString(out var s) ? s : Raw(e.Error),
            ApiException<CreateProductFamilyError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(e.Error),
            ApiException<CreateProductError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(e.Error),
            ApiException<CreateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(e.Error),
            ApiException<UpdateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(e.Error),
            ApiException<PauseSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(e.Error),
            ApiException<ResumeSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(e.Error),
            ApiException<ReactivateSubscriptionError> e => e.Error.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Raw(e.Error),
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var c) && c.TryGetErrorListResponse1(out var b)
                ? Join(b.Errors) : Raw(e.Error),
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) && b.Errors != null
                ? string.Join("; ", b.Errors.Select(kv => $"{kv.Key}: {Flat(kv.Value)}").Distinct()) : Raw(e.Error),
            ApiException<UpdateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) && b.Errors != null
                ? string.Join("; ", b.Errors.Select(kv => $"{kv.Key}: {Flat(kv.Value)}").Distinct()) : Raw(e.Error),
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var b) && b.Errors != null
                ? b.Errors.ToString() : Raw(e.Error),
            _ => null,
        };
    }

    private static string Flat(System.Text.Json.JsonElement v) =>
        v.ValueKind == System.Text.Json.JsonValueKind.Array
            ? string.Join(" ", v.EnumerateArray().Select(x => x.ToString()).Distinct())
            : v.ToString();

    private static string? Raw(ApiError error) =>
        error.TryGetRawError(out var raw) ? Raw(raw) : null;

    private static string? Raw(RawError raw)
    {
        var text = raw.ReadAsString();
        return string.IsNullOrWhiteSpace(text) ? null : (text.Length > 300 ? text[..300] : text);
    }
}
