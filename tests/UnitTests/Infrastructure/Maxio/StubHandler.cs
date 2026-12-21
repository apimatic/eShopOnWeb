using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// HttpClient stub seam for the Maxio Advanced Billing SDK client (dotnet-testing): every
/// request is captured, bodies are buffered while still readable, and the responder decides
/// each response — no real network calls happen in these tests.
/// </summary>
public sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

    /// <summary>Every request, in order — retries append, so this is what you count.</summary>
    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>The serialized body of each request, captured while it is still readable.</summary>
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

    public int CountRequests(string method, string pathContains) =>
        Requests.Count(r => string.Equals(r.Method.Method, method, StringComparison.OrdinalIgnoreCase)
                            && r.RequestUri is not null
                            && r.RequestUri.PathAndQuery.Contains(pathContains, StringComparison.OrdinalIgnoreCase));
}