using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// HttpMessageHandler stub seam for the Maxio SDK client: every request is captured, and a
/// responder decides the answer. No test ever reaches the network.
/// </summary>
public sealed class MaxioStubHandler : HttpMessageHandler
{
    private readonly object _gate = new();

    /// <summary>Every request, in order — retries append.</summary>
    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>The serialized body of each request, captured while it is still readable.</summary>
    public List<string?> Bodies { get; } = new();

    /// <summary>Artificial delay applied before answering (used to widen concurrency windows).</summary>
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// Decides the response for a request. Returning null answers 404; throwing simulates a
    /// transport failure (the SDK surfaces it as SdkConnectionException).
    /// </summary>
    public Func<HttpRequestMessage, string?, HttpResponseMessage?> Responder { get; set; } = (_, _) => null;

    public IReadOnlyList<HttpRequestMessage> CapturedRequests
    {
        get { lock (_gate) { return Requests.ToList(); } }
    }

    public IReadOnlyList<string?> CapturedBodies
    {
        get { lock (_gate) { return Bodies.ToList(); } }
    }

    /// <summary>Count of captured requests matching a method and a path substring.</summary>
    public int CountRequests(HttpMethod method, string pathContains) =>
        CapturedRequests.Count(r => r.Method == method && r.RequestUri!.AbsolutePath.Contains(pathContains, StringComparison.OrdinalIgnoreCase));

    /// <summary>Body of the last captured request matching a method and path substring.</summary>
    public string? LastBody(HttpMethod method, string pathContains)
    {
        lock (_gate)
        {
            for (var i = Bodies.Count - 1; i >= 0; i--)
            {
                var request = Requests[i];
                if (request.Method == method && request.RequestUri!.AbsolutePath.Contains(pathContains, StringComparison.OrdinalIgnoreCase))
                {
                    return Bodies[i];
                }
            }
        }
        return null;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string? body = null;
        lock (_gate)
        {
            Requests.Add(request);
        }

        if (request.Content is not null)
        {
            // Buffer the body NOW — the SDK disposes the content after the attempt.
            body = await request.Content.ReadAsStringAsync(cancellationToken);
        }

        lock (_gate)
        {
            Bodies.Add(body);
        }

        if (Delay > TimeSpan.Zero)
        {
            await Task.Delay(Delay, cancellationToken);
        }

        var response = Responder(request, body)
                     ?? new HttpResponseMessage(HttpStatusCode.NotFound)
                     {
                         Content = new StringContent(string.Empty)
                     };

        response.RequestMessage = request;
        return response;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
}