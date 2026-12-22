using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.MaxioBilling;

/// <summary>
/// HttpMessageHandler stub that records requests and replays queued responses, so the
/// Maxio client can be tested against the exact request shapes defined by the Maxio
/// OpenAPI specification without network access.
/// </summary>
internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();

    public List<HttpRequestMessage> Requests { get; } = new();

    public List<string> RequestBodies { get; } = new();

    public HttpRequestMessage LastRequest => Requests[Requests.Count - 1];

    public string LastRequestBody => RequestBodies[RequestBodies.Count - 1];

    public void Enqueue(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        => _responses.Enqueue(responseFactory);

    public void EnqueueJson(HttpStatusCode statusCode, string json)
        => Enqueue(_ => new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

    public void EnqueueException(Exception exception)
        => Enqueue(_ => throw exception);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        RequestBodies.Add(request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken));

        if (_responses.Count == 0)
        {
            throw new InvalidOperationException($"No stubbed response queued for {request.Method} {request.RequestUri}.");
        }

        return _responses.Dequeue()(request);
    }
}