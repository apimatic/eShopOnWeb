using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// The one place Maxio SDK failures become <see cref="SubscriptionBillingException"/>. Every SDK call in the
/// integration goes through <see cref="CallAsync{T}"/>, so each failure kind maps the same way on every operation.
/// The caller's own cancellation is never translated.
/// </summary>
internal sealed class MaxioCallGuard
{
    private readonly ILogger _logger;

    public MaxioCallGuard(ILogger logger) => _logger = logger;

    public async Task<T> CallAsync<T>(string operation, Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call(cancellationToken).ConfigureAwait(false);
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            throw ex.Error.Match(
                onCustomerErrorResponseModel: body => FromStatus(operation, ex.StatusCode, CustomerErrorMessages(body), ex),
                otherwise: raw => FromStatus(operation, ex.StatusCode, RawMessages(raw), ex));
        }
        catch (ApiException<CreateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponseModel: body => FromStatus(operation, ex.StatusCode, body.Errors, ex),
                otherwise: raw => FromStatus(operation, ex.StatusCode, RawMessages(raw), ex));
        }
        catch (ApiException<UpdateSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onErrorListResponseModel: body => FromStatus(operation, ex.StatusCode, body.Errors, ex),
                otherwise: raw => FromStatus(operation, ex.StatusCode, RawMessages(raw), ex));
        }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onCancelSubscriptionErrorResponse: body => FromStatus(operation, ex.StatusCode, CancelErrorMessages(body), ex),
                onNoContent: raw => FromStatus(operation, ex.StatusCode, Array.Empty<string>(), ex),
                otherwise: raw => FromStatus(operation, ex.StatusCode, RawMessages(raw), ex));
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            throw ex.Error.Match(
                onString: _ => ConfiguredFamilyMissing(operation, ex),
                otherwise: raw => FromStatus(operation, ex.StatusCode, RawMessages(raw), ex));
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            throw ex.Error.Match(
                onNoContent: _ => FromStatus(operation, ex.StatusCode, Array.Empty<string>(), ex),
                otherwise: raw => FromStatus(operation, ex.StatusCode, RawMessages(raw), ex));
        }
        catch (ApiException<RawError> ex)
        {
            throw FromStatus(operation, ex.StatusCode, RawMessages(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the call may have succeeded but its result is unreadable — an unknown, never an absence.
            // non-2xx: the provider refused; only the detail was lost, so the status is kept.
            var status = (int)ex.StatusCode;
            if (status is >= 200 and < 300)
            {
                _logger.LogError(ex, "Maxio {Operation} returned HTTP {Status} with a body that could not be read as {TargetType}.",
                    operation, status, ex.TargetType.Name);
                throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                    "The billing provider returned a response that could not be processed.", providerStatusCode: status, innerException: ex);
            }
            throw FromStatus(operation, ex.StatusCode, Array.Empty<string>(), ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning("Maxio {Operation} did not answer within {Timeout}.", operation, ex.Timeout);
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Unavailable,
                "The billing provider did not respond in time. Retrying is safe.", innerException: ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex.InnerException, "Maxio {Operation} could not be reached.", operation);
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.Unavailable,
                "The billing provider could not be reached. Retrying is safe.", innerException: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex.InnerException, "Maxio {Operation} has no usable credentials (check Maxio:ApiKey).", operation);
            throw new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                "The billing provider is not available.", innerException: ex);
        }
    }

    private SubscriptionBillingException ConfiguredFamilyMissing(string operation, Exception ex)
    {
        _logger.LogError("Maxio {Operation}: the product family named by Maxio:ProductFamilyHandle does not exist on the configured site.", operation);
        return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
            "Subscription plans are not available right now.", providerStatusCode: 404, innerException: ex);
    }

    private SubscriptionBillingException FromStatus(string operation, HttpStatusCode statusCode, IReadOnlyList<string> details, Exception ex)
    {
        var status = (int)statusCode;
        switch (status)
        {
            case 401 or 403:
                // Our credentials, not the caller's fault.
                _logger.LogError("Maxio {Operation} rejected the integration's credentials (HTTP {Status}). Check Maxio:ApiKey and Maxio:Subdomain.", operation, status);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                    "The billing provider is not available.", providerStatusCode: status, innerException: ex);
            case 404:
                _logger.LogInformation("Maxio {Operation} answered HTTP 404.", operation);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.NotFound,
                    "The requested billing record was not found.", details, status, ex);
            case 408 or 425 or 429:
                _logger.LogWarning("Maxio {Operation} is throttling or timing out (HTTP {Status}).", operation, status);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.Unavailable,
                    "The billing provider is busy. Please retry shortly.", providerStatusCode: status, innerException: ex);
            case >= 400 and < 500:
                _logger.LogWarning("Maxio {Operation} refused the request (HTTP {Status}): {Reasons}", operation, status, string.Join(" | ", details));
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.Rejected,
                    details.Count > 0 ? "The billing provider rejected the request: " + string.Join(" ", details) : "The billing provider rejected the request.",
                    details, status, ex);
            case 503 or 504:
                _logger.LogWarning("Maxio {Operation} is unavailable (HTTP {Status}).", operation, status);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.Unavailable,
                    "The billing provider is temporarily unavailable. Retrying is safe.", providerStatusCode: status, innerException: ex);
            default:
                _logger.LogError("Maxio {Operation} failed with HTTP {Status}.", operation, status);
                return new SubscriptionBillingException(SubscriptionBillingErrorKind.ProviderFailure,
                    "The billing provider failed to process the request.", providerStatusCode: status, innerException: ex);
        }
    }

    private static IReadOnlyList<string> CustomerErrorMessages(CustomerErrorResponseModel body)
    {
        if (body.Errors is null) return Array.Empty<string>();
        return body.Errors.Match<IReadOnlyList<string>>(
            onCustomerError: e => string.IsNullOrWhiteSpace(e.Customer) ? Array.Empty<string>() : new[] { e.Customer! },
            onListOfString: list => list,
            otherwise: raw => MessagesFromJson(raw));
    }

    private static IReadOnlyList<string> CancelErrorMessages(CancelSubscriptionErrorResponse body) =>
        body.Match<IReadOnlyList<string>>(
            onErrorListResponseModel: list => list.Errors,
            onSingleErrorResponseModel: single => new[] { single.Error },
            otherwise: raw => MessagesFromJson(raw));

    /// <summary>Best effort: pulls Maxio's <c>errors</c>/<c>error</c> strings out of an untyped body. Never throws.</summary>
    private static IReadOnlyList<string> RawMessages(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            return MessagesFromJson(doc.RootElement);
        }
        catch (JsonException)
        {
            return Array.Empty<string>(); // not JSON (e.g. an HTML gateway page) — never echo it
        }
    }

    private static IReadOnlyList<string> MessagesFromJson(JsonElement root)
    {
        var messages = new List<string>();
        if (root.ValueKind != JsonValueKind.Object) return messages;

        if (root.TryGetProperty("errors", out var errors))
        {
            if (errors.ValueKind == JsonValueKind.Array)
                messages.AddRange(errors.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
            else if (errors.ValueKind == JsonValueKind.Object)
                foreach (var property in errors.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String) messages.Add(property.Value.GetString()!);
                    else if (property.Value.ValueKind == JsonValueKind.Array)
                        messages.AddRange(property.Value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
                }
        }
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
            messages.Add(error.GetString()!);

        return messages;
    }
}
