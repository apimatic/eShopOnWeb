using System.Net;
using System.Text;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Stands in for the Maxio API: answers each request from a queue of canned responses and records
/// what was sent.
/// </summary>
public sealed class StubMaxioHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();

    public List<RecordedRequest> Requests { get; } = new();

    public StubMaxioHandler Respond(HttpStatusCode statusCode, string json = "")
    {
        _responses.Enqueue(_ => new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        return this;
    }

    public StubMaxioHandler Fail(Exception exception)
    {
        _responses.Enqueue(_ => throw exception);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Func<HttpRequestMessage, HttpResponseMessage> respond;
        lock (_responses)
        {
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            if (!_responses.TryDequeue(out respond!))
            {
                throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
            }
        }

        return respond(request);
    }

    public sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Authorization, string? Body);
}
