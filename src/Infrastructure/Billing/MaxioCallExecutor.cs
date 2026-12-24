using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Applies the 30-second budget shared by every Maxio call in one HTTP request
/// and translates transport/auth/deserialization failures into sanitized errors.
/// Operation-specific API errors are intentionally left for their typed catches.
/// </summary>
public sealed class MaxioCallExecutor : IDisposable
{
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    private readonly ILogger<MaxioCallExecutor> _logger;
    private CancellationTokenSource? _budgetSource;

    public MaxioCallExecutor(ILogger<MaxioCallExecutor> logger)
    {
        _logger = logger;
    }

    public async Task<T> ExecuteAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var budgetToken = GetBudgetToken(cancellationToken);

        try
        {
            var result = await call(budgetToken).ConfigureAwait(false);
            _logger.LogDebug(
                "Maxio operation {Operation} completed in {ElapsedMilliseconds} ms.",
                operation,
                stopwatch.ElapsedMilliseconds);
            return result;
        }
        catch (OperationCanceledException exception) when (
            _budgetSource?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Maxio operation {Operation} exceeded the {BudgetSeconds}-second request budget.",
                operation,
                RequestBudget.TotalSeconds);
            throw new BillingTimeoutException(
                "The billing operation exceeded its time budget.",
                exception);
        }
        catch (ResponseDeserializationException exception)
        {
            _logger.LogError(
                exception,
                "Maxio operation {Operation} returned an unreadable response with status {StatusCode}.",
                operation,
                (int)exception.StatusCode);

            if ((int)exception.StatusCode is >= 200 and < 300)
            {
                throw new BillingUnknownOutcomeException(
                    "The billing provider returned a response that could not be processed.",
                    (int)exception.StatusCode,
                    exception);
            }

            throw new BillingProviderException(
                BillingFailureKind.ResponseUnreadable,
                "The billing provider returned a response that could not be processed.",
                (int)exception.StatusCode,
                exception);
        }
        catch (SdkTimeoutException exception)
        {
            _logger.LogWarning(
                exception,
                "Maxio operation {Operation} timed out after {ElapsedMilliseconds} ms.",
                operation,
                stopwatch.ElapsedMilliseconds);
            throw new BillingTimeoutException(
                "The billing provider did not respond in time.",
                exception);
        }
        catch (SdkConnectionException exception)
        {
            _logger.LogWarning(
                exception,
                "Maxio operation {Operation} lost its connection after {ElapsedMilliseconds} ms.",
                operation,
                stopwatch.ElapsedMilliseconds);
            throw new BillingTransportException(
                "The billing provider could not be reached.",
                exception);
        }
        catch (AuthSchemeException exception)
        {
            _logger.LogError(
                exception,
                "Maxio operation {Operation} could not authenticate.",
                operation);
            throw new BillingProviderException(
                BillingFailureKind.Provider,
                "Billing provider authentication is not configured correctly.",
                null,
                exception);
        }
    }

    public void Dispose()
    {
        _budgetSource?.Dispose();
    }

    private CancellationToken GetBudgetToken(CancellationToken cancellationToken)
    {
        if (_budgetSource is null)
        {
            _budgetSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _budgetSource.CancelAfter(RequestBudget);
        }

        return _budgetSource.Token;
    }
}