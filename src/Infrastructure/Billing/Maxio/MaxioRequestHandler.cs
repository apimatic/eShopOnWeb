using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Limits concurrency, retries failed reads and logs calls to Maxio.
/// Writes are never retried here, because a failed response does not mean the write did not happen.
/// 429 is not retried either: Maxio asks clients to back off for minutes, longer than a shopper would wait.
/// </summary>
public class MaxioRequestHandler : DelegatingHandler
{
    private const int MaxReadAttempts = 3;

    // Maxio processes up to 4 calls per site at once; more are queued and eventually refused.
    private static readonly SemaphoreSlim Slots = new(4);

    private readonly ILogger<MaxioRequestHandler> _logger;

    public MaxioRequestHandler(ILogger<MaxioRequestHandler> logger)
    {
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var attempts = request.Method == HttpMethod.Get ? MaxReadAttempts : 1;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var response = await SendOnceAsync(request, cancellationToken);
                if (attempt == attempts || !IsRetryable(response.StatusCode))
                {
                    return response;
                }

                response.Dispose();
            }
            catch (HttpRequestException ex) when (attempt < attempts)
            {
                _logger.LogWarning("Maxio {Method} {Path} failed, will retry: {Error}", request.Method, request.RequestUri?.AbsolutePath, ex.Message);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt) + Random.Shared.Next(100)), cancellationToken);
        }
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Slots.WaitAsync(cancellationToken);
        try
        {
            var stopwatch = Stopwatch.StartNew();
            var response = await base.SendAsync(request, cancellationToken);

            // The query string is left out because it can hold a user's email address.
            _logger.Log(response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound ? LogLevel.Information : LogLevel.Warning,
                "Maxio {Method} {Path} responded {StatusCode} in {ElapsedMs} ms",
                request.Method, request.RequestUri?.AbsolutePath, (int)response.StatusCode, stopwatch.ElapsedMilliseconds);

            return response;
        }
        finally
        {
            Slots.Release();
        }
    }

    private static bool IsRetryable(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.RequestTimeout || (int)statusCode >= 500;
}
