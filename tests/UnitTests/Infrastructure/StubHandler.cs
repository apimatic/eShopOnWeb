using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

/// <summary>
/// HttpMessageHandler stub for driving the Maxio Advanced Billing SDK client without a network —
/// the SDK's HttpClient seam. Captures every request (retries append) and buffers each request
/// body while it is still readable (the SDK disposes request content after each attempt).
/// </summary>
public sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string?> Bodies { get; } = new();

    public string? LastBody => Bodies.Count == 0 ? null : Bodies[^1];
    public HttpRequestMessage? LastRequest => Requests.Count == 0 ? null : Requests[^1];

    public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync().Result);
        var response = _responder(request);
        response.RequestMessage = request;   // real HttpClient sets this; some retry predicates read it
        return Task.FromResult(response);
    }

    public int CountRequests(string method, string absolutePath)
    {
        var count = 0;
        foreach (var request in Requests)
        {
            if (string.Equals(request.Method.Method, method, StringComparison.Ordinal) &&
                string.Equals(request.RequestUri?.AbsolutePath, absolutePath, StringComparison.Ordinal))
            {
                count++;
            }
        }

        return count;
    }
}