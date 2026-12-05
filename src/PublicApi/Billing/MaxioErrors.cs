using System;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The single place where Maxio SDK failures become <see cref="BillingException"/>s.
/// </summary>
public static class MaxioErrors
{
    public static async Task<T> RunAsync<T>(Func<Task<T>> call, ILogger logger, string what)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex) { throw Api(ex, ex.Error.ReadAsString(), logger, what); }
        catch (ApiException<CreateProductError> ex) { throw Api(ex, Describe(ex.Error), logger, what); }
        catch (ApiException<CreateProductFamilyError> ex) { throw Api(ex, Describe(ex.Error), logger, what); }
        catch (ApiException<CreateCustomerError> ex) { throw Api(ex, Describe(ex.Error), logger, what); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Api(ex, Describe(ex.Error), logger, what); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Api(ex, Describe(ex.Error), logger, what); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Api(ex, Describe(ex.Error), logger, what); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Api(ex, Describe(ex.Error), logger, what); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Api(ex, Describe(ex.Error), logger, what); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Api(ex, Describe(ex.Error), logger, what); }
        catch (ApiException<CreateProductCurrencyPricesError> ex) { throw Api(ex, Describe(ex.Error), logger, what); }
        catch (ApiException<UpdateProductCurrencyPricesError> ex) { throw Api(ex, Describe(ex.Error), logger, what); }
        catch (ApiException<CancelSubscriptionError> ex) { throw Api(ex, Describe(ex.Error), logger, what); }
        catch (ResponseDeserializationException ex)
        {
            logger.LogError(ex, "Maxio {What}: unreadable response (status {Status})", what, (int)ex.StatusCode);
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex) // any other typed error body
        {
            throw Api(ex, "", logger, what);
        }
        catch (SdkTimeoutException ex)
        {
            logger.LogError(ex, "Maxio {What}: timeout", what);
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            logger.LogError(ex, "Maxio {What}: unreachable", what);
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            logger.LogError(ex, "Maxio {What}: credentials missing or not applicable", what);
            throw new BillingException(502, "The billing system credentials are not usable.", ex);
        }
    }

    /// <summary>True when a write may have reached Maxio although we got no usable answer.</summary>
    public static bool IsUnknownOutcome(BillingException ex) =>
        ex.InnerException is SdkConnectionException or ResponseDeserializationException { StatusCode: >= System.Net.HttpStatusCode.OK and < System.Net.HttpStatusCode.MultipleChoices };

    private static BillingException Api(ApiException ex, string body, ILogger logger, string what)
    {
        var status = (int)ex.StatusCode;
        var reason = Reason(body);
        if (status is 401 or 403)
        {
            logger.LogError("Maxio {What}: our credentials were refused (status {Status})", what, status);
            return new BillingException(502, "The billing system refused the application's credentials.", ex);
        }
        if (status == 429)
        {
            logger.LogWarning("Maxio {What}: rate limited. {Body}", what, body);
            return new BillingException(503, "The billing system is temporarily busy; try again later.", ex);
        }
        if (status is >= 400 and < 500)
        {
            logger.LogWarning("Maxio {What}: refused with {Status}: {Reason}", what, status, reason);
            return new BillingException(status, reason, ex);
        }
        logger.LogError("Maxio {What}: failed with {Status}: {Reason}", what, status, reason);
        return new BillingException(502, $"The billing system failed ({status}).", ex);
    }

    private static string Reason(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "The billing system refused the request.";
        }
        return body.Length > 500 ? body[..500] : body;
    }

    private static string Describe(ApiError error)
    {
        if (error.TryGetRawError(out var raw)) { return raw.ReadAsString(); }
        return error switch
        {
            CreateProductError e when e.TryGetErrorListResponse1(out var b) => Errors(b),
            CreateProductFamilyError e when e.TryGetErrorListResponse1(out var b) => Errors(b),
            CreateSubscriptionError e when e.TryGetErrorListResponse1(out var b) => Errors(b),
            UpdateSubscriptionError e when e.TryGetErrorListResponse1(out var b) => Errors(b),
            PauseSubscriptionError e when e.TryGetErrorListResponse1(out var b) => Errors(b),
            ResumeSubscriptionError e when e.TryGetErrorListResponse1(out var b) => Errors(b),
            ReactivateSubscriptionError e when e.TryGetErrorListResponse1(out var b) => Errors(b),
            MigrateSubscriptionProductError e when e.TryGetErrorListResponse1(out var b) => Errors(b),
            CreateCustomerError e when e.TryGetCustomerErrorResponse1(out var b) => JsonSerializer.Serialize(b),
            CreateProductCurrencyPricesError e when e.TryGetErrorArrayMapResponse1(out var b) => JsonSerializer.Serialize(b),
            UpdateProductCurrencyPricesError e when e.TryGetErrorArrayMapResponse1(out var b) => JsonSerializer.Serialize(b),
            CancelSubscriptionError e when e.TryGetCancelSubscriptionErrorResponse(out var b) => JsonSerializer.Serialize(b),
            _ => string.Empty
        };
    }

    private static string Errors(ErrorListResponse1 list) => string.Join("; ", list.Errors);
}
