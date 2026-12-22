using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// HttpMessageHandler stub that records requests and replies from a route table.
/// Routes are matched on "METHOD /path" (query string ignored).
/// </summary>
internal sealed class StubMaxioHandler : HttpMessageHandler
{
    public sealed record RecordedRequest(HttpMethod Method, string Path, string? Body, string? Authorization);

    public List<RecordedRequest> Requests { get; } = new();

    public Func<HttpRequestMessage, HttpResponseMessage>? Responder { get; set; }

    public StubMaxioHandler On(string methodAndPath, HttpStatusCode statusCode, string jsonBody)
    {
        _routes[methodAndPath] = (statusCode, jsonBody);
        return this;
    }

    private readonly Dictionary<string, (HttpStatusCode StatusCode, string Body)> _routes = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri is null ? "/" : request.RequestUri.AbsolutePath;
        Requests.Add(new RecordedRequest(request.Method, path, body,
            request.Headers.Authorization is null ? null : $"{request.Headers.Authorization.Scheme} {request.Headers.Authorization.Parameter}"));

        if (Responder is not null)
        {
            return Responder(request);
        }

        var key = $"{request.Method} {path}";
        if (_routes.TryGetValue(key, out var route))
        {
            return new HttpResponseMessage(route.StatusCode)
            {
                Content = new StringContent(route.Body, System.Text.Encoding.UTF8, "application/json")
            };
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("{\"errors\":[\"stub: no route configured\"]}", System.Text.Encoding.UTF8, "application/json")
        };
    }
}