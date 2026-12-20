using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.SubscriptionBillingTests;

internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Body, AuthenticationHeaderValue? Authorization);

/// <summary>Scripted HTTP transport used to verify the Maxio wire contract without network calls.</summary>
internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _scriptedResponses = new();

    public List<RecordedRequest> Requests { get; } = new();

    public StubHttpMessageHandler RespondWith(HttpStatusCode statusCode, string json)
    {
        _scriptedResponses.Enqueue(_ => new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, body, request.Headers.Authorization));

        if (_scriptedResponses.Count == 0)
        {
            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        }

        return _scriptedResponses.Dequeue()(request);
    }
}
