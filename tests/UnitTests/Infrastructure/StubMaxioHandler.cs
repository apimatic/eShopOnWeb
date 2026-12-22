using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

/// <summary>
/// HttpMessageHandler stub that routes Maxio API calls by method + path so the billing
/// service's idempotency logic can be exercised without network access.
/// </summary>
internal sealed class StubMaxioHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _router;

    public StubMaxioHandler(Func<HttpRequestMessage, string, HttpResponseMessage> router)
    {
        _router = router;
    }

    public List<SentRequest> Sent { get; } = new();

    public int Count(HttpMethod method, string pathContains) =>
        Sent.Count(request =>
            request.Method == method &&
            request.Path.Contains(pathContains, StringComparison.Ordinal));

    public string? LastBodyFor(HttpMethod method, string pathContains) =>
        Sent.LastOrDefault(request =>
            request.Method == method &&
            request.Path.Contains(pathContains, StringComparison.Ordinal))?.Body;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken);

        var sent = new SentRequest(request.Method, request.RequestUri!.PathAndQuery, body);
        Sent.Add(sent);

        return _router(request, body);
    }

    public static HttpResponseMessage Json(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    internal sealed record SentRequest(HttpMethod Method, string Path, string Body);
}