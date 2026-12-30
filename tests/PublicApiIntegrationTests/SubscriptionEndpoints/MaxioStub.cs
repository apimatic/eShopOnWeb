using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A fake Maxio site behind the SDK's own named HttpClient: routes by method + path, records every request
/// (with its body, read while still readable) so tests can count what was actually sent.
/// </summary>
public sealed class MaxioStub : HttpMessageHandler
{
    public sealed record Sent(HttpMethod Method, string Path, string Query, string? Body);

    private readonly List<(HttpMethod Method, Func<string, bool> Path, Func<HttpRequestMessage, HttpResponseMessage> Respond)> _routes = new();
    public ConcurrentQueue<Sent> Requests { get; } = new();

    public MaxioStub On(HttpMethod method, string path, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        _routes.Insert(0, (method, p => p == path, respond));
        return this;
    }

    public MaxioStub On(HttpMethod method, string path, HttpStatusCode status, string json) =>
        On(method, path, _ => Json(status, json));

    public int Count(HttpMethod method, string path) => Requests.Count(r => r.Method == method && r.Path == path);

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        Requests.Enqueue(new Sent(request.Method, path, request.RequestUri.Query, body));

        var route = _routes.FirstOrDefault(r => r.Method == request.Method && r.Path(path));
        var response = route.Respond is null
            ? Json(HttpStatusCode.NotFound, """{"errors":["no stub route"]}""")
            : route.Respond(request);
        response.RequestMessage = request;
        return response;
    }

    /// <summary>A PublicApi host whose Maxio calls all land on this stub.</summary>
    public WebApplicationFactory<Program> CreateHost() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => this)));

    // ---- canned Maxio bodies ----

    public const string Family = "/product_families/handle:test-family/products.json";

    public static string Products(params (string Handle, long Cents)[] products) =>
        "[" + string.Join(",", products.Select((p, i) =>
            $$$"""{"product":{"id":{{{100 + i}}},"handle":"{{{p.Handle}}}","name":"{{{p.Handle}}} plan","price_in_cents":{{{p.Cents}}},"interval":1,"interval_unit":"month"}}""")) + "]";

    public static string Customer(int id, string reference) =>
        $$$"""{"customer":{"id":{{{id}}},"reference":"{{{reference}}}","email":"demouser@microsoft.com"}}""";

    public static string SubscriptionJson(int id, int customerId, string handle, string state, long cents = 29900) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\",\"product_price_in_cents\":" + cents +
            ",\"current_period_ends_at\":\"2027-01-30T10:00:00-05:00\",\"customer\":{\"id\":" + customerId +
            "},\"product\":{\"handle\":\"" + handle + "\",\"name\":\"" + handle + " plan\",\"price_in_cents\":" + cents + "}}}";

    public static string SubscriptionList(params string[] subscriptions) => "[" + string.Join(",", subscriptions) + "]";
}
