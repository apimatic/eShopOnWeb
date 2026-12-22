using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

/// <summary>
/// An <see cref="HttpMessageHandler"/> seam for the Maxio SDK client: every request the
/// SDK sends is captured (retries append, so this is what you count), request bodies are
/// buffered while still readable, and a responder function produces each response.
/// </summary>
public sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>The serialized body of each request, captured while it is still readable.</summary>
    public List<string?> Bodies { get; } = new();

    public string? LastBody => Bodies.Count == 0 ? null : Bodies[^1];

    public HttpRequestMessage? LastRequest => Requests.Count == 0 ? null : Requests[^1];

    public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync(cancellationToken).Result);
        var response = _responder(request);
        response.RequestMessage = request; // real HttpClient sets this; some retry predicates read it
        return Task.FromResult(response);
    }
}