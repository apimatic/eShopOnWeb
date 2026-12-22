using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Stub <see cref="HttpMessageHandler"/> standing in for the Maxio transport in tests — the SDK's
/// HttpClient seam. Routes each request to the operation it represents (wire routes grounded in the
/// SDK's generated Api files) and lets each test supply the responder. Captures every request and
/// its serialized body while the body is still readable.
/// </summary>
internal sealed class StubMaxioHandler : HttpMessageHandler
{
    public List<string> Kinds { get; } = new();

    public List<HttpRequestMessage> Requests { get; } = new();

    public List<string?> Bodies { get; } = new();

    public Func<HttpRequestMessage, string, HttpResponseMessage>? Responder { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var kind = RouteKind(request);
        Kinds.Add(kind);
        Requests.Add(request);

        // Buffer the body NOW — the SDK disposes the request content after each attempt.
        string? body = null;
        if (request.Content is not null)
        {
            body = request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
        }
        Bodies.Add(body);

        var response = Responder?.Invoke(request, kind)
            ?? throw new InvalidOperationException($"No stub responder configured for '{kind}'.");
        response.RequestMessage = request;
        return Task.FromResult(response);
    }

    /// <summary>
    /// Maps a request to the in-scope operation by method + wire path (the routes live in the
    /// SDK's generated Api files: /customers.json, /customers/lookup.json,
    /// /customers/{id}/subscriptions.json, /subscriptions.json, /subscriptions/lookup.json,
    /// /product_families/{id}/products.json).
    /// </summary>
    public static string RouteKind(HttpRequestMessage request)
    {
        var path = request.RequestUri?.AbsolutePath ?? string.Empty;
        var method = request.Method.Method;

        if (method == "POST" && path.EndsWith("/customers.json", StringComparison.Ordinal))
        {
            return "create-customer";
        }

        if (method == "POST" && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            return "create-subscription";
        }

        if (method == "GET" && path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
        {
            return "read-customer-by-ref";
        }

        if (method == "GET" && path.Contains("/subscriptions/lookup.json", StringComparison.Ordinal))
        {
            return "find-subscription";
        }

        if (method == "GET" && path.Contains("/customers/", StringComparison.Ordinal)
            && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            return "list-customer-subscriptions";
        }

        if (method == "GET" && path.EndsWith("/products.json", StringComparison.Ordinal))
        {
            return "list-family-products";
        }

        return $"{method} {path}";
    }
}