using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// HttpMessageHandler stub that records requests and replays queued responses,
/// so MaxioClient can be tested without network access.
/// </summary>
internal sealed class FakeHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses = new();

    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string> RequestBodies { get; } = new();

    public FakeHttpMessageHandler EnqueueJson(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        _responses.Enqueue(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        return this;
    }

    public FakeHttpMessageHandler EnqueueStatus(HttpStatusCode statusCode)
    {
        _responses.Enqueue(new HttpResponseMessage(statusCode));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        RequestBodies.Add(request.Content is not null
            ? await request.Content.ReadAsStringAsync(cancellationToken)
            : string.Empty);

        if (_responses.Count == 0)
        {
            throw new InvalidOperationException("FakeHttpMessageHandler has no queued response for this request.");
        }

        return _responses.Dequeue();
    }
}