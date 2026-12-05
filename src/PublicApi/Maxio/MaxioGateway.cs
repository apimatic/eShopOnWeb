using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The single place SDK calls are bounded and SDK failures become <see cref="BillingException"/>s.
/// Reads keep the SDK retries; writes never get SDK retries (the app settles unknown outcomes itself).
/// </summary>
public class MaxioGateway
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(100);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(150);

    private readonly ILogger<MaxioGateway> _logger;

    public MaxioGateway(MaxioAdvancedBillingClient client, ILogger<MaxioGateway> logger)
    {
        Client = client;
        _logger = logger;
    }

    public MaxioAdvancedBillingClient Client { get; }

    /// <summary>A Case-B operation (throws ApiException of RawError).</summary>
    public Task<T> ReadRaw<T>(string operation, Func<RequestOptions?, CancellationToken, Task<T>> call, CancellationToken ct)
        => Run<T, RawError>(operation, call, false, null, ct);

    public Task<T> WriteRaw<T>(string operation, Func<RequestOptions?, CancellationToken, Task<T>> call, CancellationToken ct)
        => Run<T, RawError>(operation, call, true, null, ct);

    /// <summary>A Case-A operation; <paramref name="detail"/> turns the typed error body into a reason.</summary>
    public Task<T> Read<T, TError>(string operation, Func<RequestOptions?, CancellationToken, Task<T>> call,
        Func<TError, string?> detail, CancellationToken ct) where TError : ApiError
        => Run(operation, call, false, detail, ct);

    public Task<T> Write<T, TError>(string operation, Func<RequestOptions?, CancellationToken, Task<T>> call,
        Func<TError, string?> detail, CancellationToken ct) where TError : ApiError
        => Run(operation, call, true, detail, ct);

    private async Task<T> Run<T, TError>(string operation, Func<RequestOptions?, CancellationToken, Task<T>> call,
        bool write, Func<TError, string?>? detail, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(write ? WriteBudget : ReadBudget);
        RequestOptions? options = write
            ? new RequestOptions { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(125) }
            : null;
        var started = DateTime.UtcNow;
        try
        {
            var result = await call(options, cts.Token);
            _logger.LogInformation("Maxio {Operation} ok in {Elapsed} ms", operation, (int)(DateTime.UtcNow - started).TotalMilliseconds);
            return result;
        }
        catch (ApiException<TError> ex)
        {
            string? reason = null;
            if (ex.Error is RawError raw)
            {
                _logger.LogWarning("Maxio {Operation} failed: HTTP {Status} {Body}", operation, (int)ex.StatusCode, Truncate(raw.ReadAsString()));
            }
            else if (detail != null)
            {
                reason = detail(ex.Error);
                _logger.LogWarning("Maxio {Operation} failed: HTTP {Status} {Reason}", operation, (int)ex.StatusCode, reason);
            }
            throw Map(ex.StatusCode, reason, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} returned an unreadable body (HTTP {Status})", operation, (int)ex.StatusCode);
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new BillingOutcomeUnknownException("The billing provider response could not be read; the outcome is unknown.", ex);
            throw Map(ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            _logger.LogWarning("Maxio {Operation} failed: HTTP {Status}", operation, (int)ex.StatusCode);
            throw Map(ex.StatusCode, null, ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio {Operation} connection failure", operation);
            throw new BillingOutcomeUnknownException("The billing provider did not answer; the outcome may be unknown.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio {Operation}: credentials missing or unusable", operation);
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Maxio {Operation} exceeded its time budget", operation);
            throw new BillingOutcomeUnknownException("The billing provider took too long to answer; the outcome may be unknown.", ex);
        }
    }

    private static BillingException Map(HttpStatusCode status, string? reason, Exception inner)
    {
        var code = (int)status;
        string suffix = string.IsNullOrWhiteSpace(reason) ? "" : ": " + reason;
        return code switch
        {
            401 or 403 => new BillingException(502, "The billing provider is unavailable.", inner),
            429 => new BillingException(503, "The billing provider is busy; try again shortly.", inner),
            404 => new BillingException(404, "Not found at the billing provider.", inner),
            400 or 409 or 422 => new BillingException(409, "The billing provider refused the request" + suffix, inner),
            _ => new BillingException(502, "The billing provider failed to process the request.", inner),
        };
    }

    private static string Truncate(string s) => s.Length <= 500 ? s : s[..500];
}
