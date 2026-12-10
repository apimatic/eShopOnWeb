using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The one place that calls Maxio for an inbound request: it bounds the whole call with a single
/// budget and translates every SDK failure into a 4xx/5xx answer with a reason.
/// </summary>
public class MaxioFacade
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioFacade> _logger;

    public MaxioFacade(MaxioAdvancedBillingClient client, MaxioSettings settings, ILogger<MaxioFacade> logger)
    {
        _client = client;
        _settings = settings;
        _logger = logger;
    }

    public async Task<IResult> RunAsync(HttpContext http, Func<MaxioAdvancedBillingClient, CancellationToken, Task<IResult>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(_settings.CallBudget);
        try
        {
            return await work(_client, cts.Token);
        }
        catch (MaxioProblem p)
        {
            return Problem(p.Status, p.Message);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body ({Status}) trace {Trace}", (int)ex.StatusCode, http.TraceIdentifier);
            return (int)ex.StatusCode is >= 200 and < 300
                ? Problem(502, "The billing system answered but its reply could not be read; the outcome is unknown.")
                : Translate((int)ex.StatusCode, "the billing system rejected the request", http);
        }
        catch (ApiException<RawError> ex)
        {
            return Translate((int)ex.StatusCode, Truncate(ex.Error.ReadAsString()), http);
        }
        catch (ApiException<CreateProductError> ex) { return Translate((int)ex.StatusCode, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null), http); }
        catch (ApiException<CreateProductFamilyError> ex) { return Translate((int)ex.StatusCode, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null), http); }
        catch (ApiException<CreateProductCurrencyPricesError> ex) { return Translate((int)ex.StatusCode, Describe(ex.Error.TryGetErrorArrayMapResponse1(out var b) ? b : null), http); }
        catch (ApiException<CreateCustomerError> ex) { return Translate((int)ex.StatusCode, Describe(ex.Error.TryGetCustomerErrorResponse1(out var b) ? b : null), http); }
        catch (ApiException<CreateSubscriptionError> ex) { return Translate((int)ex.StatusCode, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null), http); }
        catch (ApiException<UpdateSubscriptionError> ex) { return Translate((int)ex.StatusCode, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null), http); }
        catch (ApiException<PauseSubscriptionError> ex) { return Translate((int)ex.StatusCode, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null), http); }
        catch (ApiException<ResumeSubscriptionError> ex) { return Translate((int)ex.StatusCode, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null), http); }
        catch (ApiException<ReactivateSubscriptionError> ex) { return Translate((int)ex.StatusCode, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null), http); }
        catch (ApiException<MigrateSubscriptionProductError> ex) { return Translate((int)ex.StatusCode, Describe(ex.Error.TryGetErrorListResponse1(out var b) ? b : null), http); }
        catch (ApiException<CancelSubscriptionError> ex)
        {
            var reason = ex.Error.TryGetCancelSubscriptionErrorResponse(out var b) ? Describe(b) : null;
            return Translate((int)ex.StatusCode, reason, http);
        }
        catch (ApiException ex) { return Translate((int)ex.StatusCode, null, http); }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out, trace {Trace}", http.TraceIdentifier);
            return Problem(504, "The billing system did not answer in time.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable, trace {Trace}", http.TraceIdentifier);
            return Problem(502, "The billing system could not be reached.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            return Problem(502, "The billing system is not available.");
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Problem(503, "The billing system did not answer within the time budget.");
        }
    }

    /// <summary>True when an <see cref="ApiException"/> from a lookup means "not found".</summary>
    public static bool IsNotFound(ApiException ex) => ex.StatusCode == HttpStatusCode.NotFound;

    public static IResult Problem(int status, string reason) =>
        Results.Json(new { statusCode = status, message = reason }, statusCode: status);

    private IResult Translate(int status, string? reason, HttpContext http)
    {
        _logger.LogWarning("Maxio answered {Status}: {Reason} (trace {Trace})", status, reason, http.TraceIdentifier);
        // Our own credentials or quota: not the caller's fault.
        if (status is 401 or 403) return Problem(502, "The billing system is not available.");
        if (status == 429) return Problem(503, "The billing system is busy, try again later.");
        if (status == 404) return Problem(404, string.IsNullOrWhiteSpace(reason) ? "Not found in the billing system." : reason);
        if (status is >= 400 and < 500) return Problem(status, string.IsNullOrWhiteSpace(reason) ? "The billing system refused the request." : reason);
        return Problem(502, "The billing system failed to process the request.");
    }

    private static string? Describe(object? body) => body == null ? null : Truncate(JsonSerializer.Serialize(body));

    private static string Truncate(string s) => s.Length <= 500 ? s : s[..500];
}
