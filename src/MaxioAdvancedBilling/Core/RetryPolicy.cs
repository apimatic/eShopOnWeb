using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Authentication;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.Logging;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Core;

internal sealed class RetryPolicy
{
    private static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(1);

    [ThreadStatic] private static Random? _jitter;

    private static Random Jitter => _jitter ??= new Random(Guid.NewGuid().GetHashCode());

    private readonly RetryOptions _options;
    private readonly TimeProvider _clock;
    private readonly int _maxRetries;
    private readonly HashSet<HttpMethod> _idempotentMethods;
    private readonly HashSet<HttpStatusCode> _statusCodesToRetry;

    public RetryPolicy(RetryOptions options, TimeProvider clock)
    {
        if (options.Delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RetryOptions.Delay), options.Delay,
                "The retry delay must not be negative.");

        if (options.BackoffFactor is not >= 1)
            throw new ArgumentOutOfRangeException(nameof(RetryOptions.BackoffFactor), options.BackoffFactor,
                "The backoff factor must be at least 1.");

        if (options.MaxJitter < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(RetryOptions.MaxJitter), options.MaxJitter,
                "The maximum jitter must not be negative.");

        _options = options;
        _clock = clock;
        _maxRetries = AsRetryCount(options.MaxRetries);
        _idempotentMethods = [.. options.IdempotentMethods];
        _statusCodesToRetry = [.. options.StatusCodesToRetry];
    }

    public async Task<HttpResponseMessage> Execute(
        ApiRequest request,
        HttpLogger.Scope log,
        RequestOptions? requestOptions,
        Func<Task<SendOutcome>> attempt,
        CancellationToken cancellationToken)
    {
        var maxRetries = requestOptions?.MaxRetries is { } perCall ? AsRetryCount(perCall) : _maxRetries;
        var replayable = request.Body.CanRetry;
        var idempotent = _idempotentMethods.Contains(request.HttpMethod);
        var retries = 0;
        var reauthenticated = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var mayRetry = replayable && retries < maxRetries;
            var sent = await attempt().ConfigureAwait(false);

            TimeSpan? retryAfter;
            RetryReason reason;

            if (sent.TryGetResponse(out var response, out var failure))
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && replayable && !reauthenticated && request.Auth.IsRevocable())
                {
                    response.Dispose();
                    cancellationToken.ThrowIfCancellationRequested();
                    reauthenticated = true;
                    log.Reauthenticating();
                    continue;
                }

                if (!(mayRetry && _statusCodesToRetry.Contains(response.StatusCode)
                        && (idempotent || SaysRequestWasNotProcessed(response.StatusCode))))
                    return response;

                retryAfter = RetryAfterDelay(response.Headers.RetryAfter, response.Headers.Date ?? _clock.GetUtcNow());
                reason = new RetryReason.Status(response.StatusCode);
                response.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!(mayRetry && idempotent))
                    throw failure;

                retryAfter = null;
                reason = new RetryReason.Failure(failure);
            }

            var delay = retryAfter
                ?? BackoffDelay(_options.Delay, _options.BackoffFactor, retries, _options.MaxJitter, Jitter.NextDouble());
            retries++;
            log.Retrying(retries, maxRetries, delay, reason);

            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, _clock, cancellationToken).ConfigureAwait(false);
        }
    }

    private static int AsRetryCount(int maxRetries) =>
        maxRetries >= 0
            ? maxRetries
            : throw new ArgumentOutOfRangeException(nameof(RetryOptions.MaxRetries), maxRetries,
                "The number of retries must not be negative.");

    private static bool SaysRequestWasNotProcessed(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout or (HttpStatusCode)425 or (HttpStatusCode)429 or HttpStatusCode.ServiceUnavailable;

    private static TimeSpan BackoffDelay(
        TimeSpan delay,
        double backoffFactor,
        int retriesMade,
        TimeSpan maxJitter,
        double jitterSample)
    {
        var backoffMs = delay == TimeSpan.Zero
            ? 0
            : delay.TotalMilliseconds * Math.Pow(backoffFactor, retriesMade);

        var jitterMs = jitterSample * maxJitter.TotalMilliseconds;

        return TimeSpan.FromMilliseconds(Math.Min(backoffMs + jitterMs, MaxDelay.TotalMilliseconds));
    }

    private static TimeSpan? RetryAfterDelay(RetryConditionHeaderValue? retryAfter, DateTimeOffset responseDate)
    {
        TimeSpan? wait = retryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } until } => until - responseDate,
            _ => null,
        };

        return wait switch
        {
            { } hint when hint > MaxDelay => MaxDelay,
            { } hint when hint > TimeSpan.Zero => hint,
            _ => null,
        };
    }
}

internal abstract record RetryReason
{
    private RetryReason() { }

    public sealed record Status(HttpStatusCode StatusCode) : RetryReason;

    public sealed record Failure(SdkConnectionException Exception) : RetryReason;
}

internal abstract record SendOutcome
{
    private SendOutcome() { }

    public static SendOutcome Responded(HttpResponseMessage response) => new ResponseOutcome(response);

    public static SendOutcome Failed(SdkConnectionException failure) => new FailureOutcome(failure);

    public abstract bool TryGetResponse(
        [NotNullWhen(true)] out HttpResponseMessage? response,
        [NotNullWhen(false)] out SdkConnectionException? failure);

    private sealed record ResponseOutcome(HttpResponseMessage Response) : SendOutcome
    {
        public override bool TryGetResponse(
            [NotNullWhen(true)] out HttpResponseMessage? response,
            [NotNullWhen(false)] out SdkConnectionException? failure)
        {
            response = Response;
            failure = null;
            return true;
        }
    }

    private sealed record FailureOutcome(SdkConnectionException Failure) : SendOutcome
    {
        public override bool TryGetResponse(
            [NotNullWhen(true)] out HttpResponseMessage? response,
            [NotNullWhen(false)] out SdkConnectionException? failure)
        {
            response = null;
            failure = Failure;
            return false;
        }
    }
}
