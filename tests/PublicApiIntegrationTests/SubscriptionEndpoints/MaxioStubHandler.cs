using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// HttpMessageHandler stub for the Maxio SDK's named HttpClient (see dotnet-testing):
/// records every request and buffers bodies while still readable.
/// </summary>
public sealed class MaxioStubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string?> Bodies { get; } = new();

    public string? LastBody => Bodies.Count == 0 ? null : Bodies[^1];

    public IReadOnlyList<HttpRequestMessage> RequestsTo(HttpMethod method, string pathContains) =>
        Requests
            .Where(r => r.Method == method && r.RequestUri is not null && r.RequestUri.AbsolutePath.Contains(pathContains))
            .ToList();

    /// <summary>The buffered body of the last request matching method + path (null if none).</summary>
    public string? BodyOf(HttpMethod method, string pathContains)
    {
        for (var i = Requests.Count - 1; i >= 0; i--)
        {
            if (Requests[i].Method == method &&
                Requests[i].RequestUri is not null &&
                Requests[i].RequestUri.AbsolutePath.Contains(pathContains))
            {
                return Bodies[i];
            }
        }

        return null;
    }

    public MaxioStubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(ct));
        var response = _responder(request);
        response.RequestMessage = request;
        return response;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
}