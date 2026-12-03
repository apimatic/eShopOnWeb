using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>An answer the app gives instead of carrying out a request: an HTTP status and a reason.</summary>
public class MaxioException : Exception
{
    public MaxioException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }

    public int Status { get; }
}

/// <summary>
/// The one boundary where Maxio failures become app answers: one catch ladder, and the reconcile step
/// for writes whose connection fails after Maxio may have acted.
/// </summary>
public class MaxioGateway
{
    private static readonly JsonSerializerOptions ReasonJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Total time one request may spend on Maxio (and on waiting for a duplicate to settle).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(ILogger<MaxioGateway> logger)
    {
        _logger = logger;
    }

    /// <summary>Runs a Maxio call, translating every failure into a <see cref="MaxioException"/>.</summary>
    public async Task<T> CallAsync<T>(Func<Task<T>> call, string operation)
    {
        try
        {
            return await call();
        }
        catch (MaxioException) { throw; }
        catch (ApiException<CreateProductError> ex) { throw Refused(operation, ex, Describe(ex.Error)); }
        catch (ApiException<CreateProductCurrencyPricesError> ex) { throw Refused(operation, ex, Describe(ex.Error)); }
        catch (ApiException<UpdateProductCurrencyPricesError> ex) { throw Refused(operation, ex, Describe(ex.Error)); }
        catch (ApiException<CreateCustomerError> ex) { throw Refused(operation, ex, Describe(ex.Error)); }
        catch (ApiException<CreateSubscriptionError> ex) { throw Refused(operation, ex, Describe(ex.Error)); }
        catch (ApiException<FindSubscriptionError> ex) { throw Refused(operation, ex, Describe(ex.Error)); }
        catch (ApiException<UpdateSubscriptionError> ex) { throw Refused(operation, ex, Describe(ex.Error)); }
        catch (ApiException<PauseSubscriptionError> ex) { throw Refused(operation, ex, Describe(ex.Error)); }
        catch (ApiException<ResumeSubscriptionError> ex) { throw Refused(operation, ex, Describe(ex.Error)); }
        catch (ApiException<CancelSubscriptionError> ex) { throw Refused(operation, ex, Describe(ex.Error)); }
        catch (ApiException<ReactivateSubscriptionError> ex) { throw Refused(operation, ex, Describe(ex.Error)); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { throw Refused(operation, ex, Describe(ex.Error)); }
        catch (ApiException<RawError> ex) { throw Refused(operation, ex, SafeText(ex.Error)); }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} returned a body that could not be read (HTTP {Status})", operation, (int)ex.StatusCode);
            throw new MaxioException(502, "Maxio returned a response the app could not process.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} timed out", operation);
            throw new MaxioException(503, "Maxio did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio {Operation} could not be reached", operation);
            throw new MaxioException(503, "Maxio could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are missing or could not be applied");
            throw new MaxioException(502, "The billing system is not available.", ex);
        }
    }

    /// <summary>
    /// Runs a write. When its connection fails after Maxio may have acted, <paramref name="reconcile"/> re-reads
    /// provider state: a non-null result means the write landed and is the answer; null means it did not.
    /// </summary>
    public async Task<T> WriteAsync<T>(Func<Task<T>> write, Func<Task<T?>> reconcile, string operation) where T : class
    {
        try
        {
            return await CallAsync(write, operation);
        }
        catch (MaxioException ex) when (ex.InnerException is SdkConnectionException)
        {
            _logger.LogWarning(ex, "Maxio {Operation} outcome unknown; re-reading", operation);
            var found = await CallAsync(reconcile, operation + ".reconcile");
            if (found is not null) { return found; }
            throw new MaxioException(503, "Maxio could not be reached; the request was not carried out.", ex);
        }
    }

    private MaxioException Refused(string operation, ApiException ex, string reason)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio {Operation} answered HTTP {Status}: {Reason}", operation, status, reason);
        return status switch
        {
            404 => new MaxioException(404, $"Not found in Maxio: {reason}", ex),
            401 or 403 => new MaxioException(502, "The billing system rejected the app's credentials.", ex),
            429 => new MaxioException(503, "The billing system is busy; try again shortly.", ex),
            >= 500 => new MaxioException(502, "The billing system failed to answer.", ex),
            _ => new MaxioException(422, reason, ex),
        };
    }

    private static string SafeText(RawError raw)
    {
        var text = raw.ReadAsString();
        if (string.IsNullOrWhiteSpace(text)) { return $"HTTP {(int)raw.StatusCode}"; }
        return text.Length > 500 ? text[..500] : text;
    }

    private static string Describe(ApiError error) =>
        error.TryGetRawError(out var raw) ? SafeText(raw) : "Maxio refused the request.";

    private static string Join(IEnumerable<string> errors) => string.Join("; ", errors);

    private static string Describe(CreateProductError e) => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Describe((ApiError)e);
    private static string Describe(CreateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Describe((ApiError)e);
    private static string Describe(UpdateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Describe((ApiError)e);
    private static string Describe(PauseSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Describe((ApiError)e);
    private static string Describe(ResumeSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Describe((ApiError)e);
    private static string Describe(ReactivateSubscriptionError e) => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Describe((ApiError)e);
    private static string Describe(MigrateSubscriptionProductError e) => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : Describe((ApiError)e);
    private static string Describe(FindSubscriptionError e) => Describe((ApiError)e);

    private static string Describe(CreateProductCurrencyPricesError e) =>
        e.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b.Errors, ReasonJson) : Describe((ApiError)e);

    private static string Describe(UpdateProductCurrencyPricesError e) =>
        e.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b.Errors, ReasonJson) : Describe((ApiError)e);

    private static string Describe(CreateCustomerError e) =>
        e.TryGetCustomerErrorResponse1(out var b) ? JsonSerializer.Serialize(b.Errors, ReasonJson) : Describe((ApiError)e);

    private static string Describe(CancelSubscriptionError e) =>
        e.TryGetCancelSubscriptionErrorResponse(out var b) ? JsonSerializer.Serialize(b, ReasonJson) : Describe((ApiError)e);
}
