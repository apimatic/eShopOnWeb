using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out; becomes a 4xx (or 5xx for provider trouble) with a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public IReadOnlyList<string> Reasons { get; }

    public BillingException(int status, string message, IReadOnlyList<string>? reasons = null) : base(message)
    {
        Status = status;
        Reasons = reasons ?? Array.Empty<string>();
    }
}

public class BillingRunner
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    private readonly ILogger<BillingRunner> _logger;

    public BillingRunner(ILogger<BillingRunner> logger) => _logger = logger;

    /// <summary>The caller's identity: the JWT name claim.</summary>
    public static string UserName(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(401, "The token carries no user name.");
        return name;
    }

    /// <summary>Runs one endpoint body under the whole-call budget and turns every failure into a status + reason.</summary>
    public async Task<IResult> RunAsync(HttpContext http, string operation, Func<CancellationToken, Task<IResult>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await body(cts.Token);
        }
        catch (BillingException ex)
        {
            return Fail(ex.Status, ex.Message, ex.Reasons);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("{Operation}: billing call budget of {Budget} exceeded", operation, Budget);
            return Fail(504, "The billing system did not answer in time.");
        }
        catch (SdkException ex)
        {
            var mapped = Translate(ex);
            if (mapped.Status >= 500) _logger.LogError(ex, "{Operation}: Maxio call failed ({Status})", operation, mapped.Status);
            else _logger.LogWarning("{Operation}: Maxio refused the request ({Status}): {Reasons}", operation, mapped.Status, string.Join("; ", mapped.Reasons));
            return Fail(mapped.Status, mapped.Message, mapped.Reasons);
        }
    }

    public static BillingException Translate(SdkException ex)
    {
        switch (ex)
        {
            case SdkTimeoutException:
                return new BillingException(504, "The billing system did not answer in time.");
            case SdkConnectionException:
                return new BillingException(503, "The billing system is unreachable.");
            case AuthSchemeException:
                return new BillingException(502, "The billing system is not available.");
            case ResponseDeserializationException:
                return new BillingException(502, "The billing system returned a response that could not be processed.");
            case ApiException api:
                var code = (int)api.StatusCode;
                var reasons = Reasons(api);
                if (code == 404) return new BillingException(404, "Not found in the billing system.", reasons);
                if (code == 422 || code == 400) return new BillingException(422, "The billing system refused the request.", reasons);
                if (code == 429) return new BillingException(503, "The billing system is temporarily unavailable.");
                return new BillingException(502, "The billing system is not available.");
            default:
                return new BillingException(502, "The billing system is not available.");
        }
    }

    private static IReadOnlyList<string> Reasons(ApiException api)
    {
        try
        {
            switch (api)
            {
                case ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l): return l.Errors;
                case ApiException<UpdateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l): return l.Errors;
                case ApiException<PauseSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l): return l.Errors;
                case ApiException<ResumeSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l): return l.Errors;
                case ApiException<ReactivateSubscriptionError> e when e.Error.TryGetErrorListResponse1(out var l): return l.Errors;
                case ApiException<MigrateSubscriptionProductError> e when e.Error.TryGetErrorListResponse1(out var l): return l.Errors;
                case ApiException<CreateProductError> e when e.Error.TryGetErrorListResponse1(out var l): return l.Errors;
                case ApiException<CreateProductFamilyError> e when e.Error.TryGetErrorListResponse1(out var l): return l.Errors;
                case ApiException<RawError> e:
                    var text = e.Error.ReadAsString();
                    return string.IsNullOrWhiteSpace(text) ? Array.Empty<string>() : new[] { Truncate(text) };
            }
        }
        catch (Exception)
        {
            // a body that cannot be read leaves only the status
        }
        return Array.Empty<string>();
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];

    private static IResult Fail(int status, string message, IReadOnlyList<string>? reasons = null)
    {
        var text = reasons is { Count: > 0 } ? $"{message} {string.Join("; ", reasons)}" : message;
        return Results.Json(new { statusCode = status, message = text, reasons = reasons ?? Array.Empty<string>() }, statusCode: status);
    }
}
