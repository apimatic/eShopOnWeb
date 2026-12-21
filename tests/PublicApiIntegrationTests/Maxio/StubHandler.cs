using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.Maxio;

/// <summary>
/// The SDK's documented test seam: an HttpClient backed by this fake handler, so no real
/// network calls happen. Every request, in order — retries append, so this is what you count.
/// Request bodies are buffered inside the handler (the SDK disposes request content after
/// each attempt). Access is locked because the concurrency test drives one handler from
/// two parallel requests.
/// </summary>
public sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
    private readonly object _gate = new();

    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string?> Bodies { get; } = new();

    public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync().Result);
        }

        var response = _responder(request);
        response.RequestMessage = request;   // real HttpClient sets this; some retry predicates read it
        return Task.FromResult(response);
    }

    public int CountRequests(HttpMethod method, string pathFragment)
    {
        lock (_gate)
        {
            return Requests.Count(r => r.Method == method && r.RequestUri?.AbsolutePath.Contains(pathFragment) == true);
        }
    }
}