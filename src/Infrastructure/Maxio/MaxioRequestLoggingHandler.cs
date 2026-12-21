using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Per-attempt observability for the Maxio SDK client, chained onto the SDK's own named
/// HttpClient (see Dependencies.ConfigureMaxioServices). Runs once per attempt, so retried
/// reads are each visible. Logs the method and path only — query strings are stripped, and
/// no request headers or bodies are ever logged (the scope carries customer PII; see
/// maxio-advanced-billing-plan.md §5 row 7). Response headers are logged at Debug, which is
/// where any provider request-id echo would be captured.
/// </summary>
public sealed class MaxioRequestLoggingHandler : DelegatingHandler
{
    private readonly ILogger<MaxioRequestLoggingHandler> _logger;

    public MaxioRequestLoggingHandler(ILogger<MaxioRequestLoggingHandler> logger)
    {
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Transport faults surface as SdkConnectionException inside the SDK; log the
            // attempt itself so a failure that never got a response is still visible.
            _logger.LogWarning(ex, "Maxio request {Method} {Path} could not be sent.", request.Method, PathOf(request));
            throw;
        }

        stopwatch.Stop();
        _logger.LogInformation(
            "Maxio {Method} {Url} → {StatusCode} ({Elapsed} ms).",
            request.Method,
            PathOf(request),
            (int)response.StatusCode,
            stopwatch.ElapsedMilliseconds);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            foreach (var header in response.Headers)
            {
                _logger.LogDebug("Maxio response header {Name}: {Value}", header.Key, string.Join(", ", header.Value));
            }
        }

        return response;
    }

    private static string PathOf(HttpRequestMessage request) =>
        request.RequestUri is null ? string.Empty : request.RequestUri.GetLeftPart(UriPartial.Path);
}