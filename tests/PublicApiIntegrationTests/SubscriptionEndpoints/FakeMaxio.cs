using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Stands in for the Maxio API below the SDK, so the whole application runs without a network.</summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private readonly List<(int Id, string Reference)> _customers = new();
    private readonly List<(int Id, int CustomerId, string Reference, string Plan)> _subscriptions = new();

    public int CustomerCount => _customers.Count;
    public int SubscriptionCount => _subscriptions.Count;

    /// <summary>Applies the next subscription create but drops the connection before answering.</summary>
    public bool DropNextCreate { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        await Task.Delay(20, cancellationToken);
        lock (_lock)
        {
            var response = Respond(request, body);
            response.RequestMessage = request;
            return response;
        }
    }

    private HttpResponseMessage Respond(HttpRequestMessage request, string? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];

        if (path == "/site.json")
        {
            return Json(200, """{"site":{"currency":"USD","relationship_invoicing_enabled":true}}""");
        }

        if (path.EndsWith("/products.json"))
        {
            return Json(200, $"[{Product("pro")}]");
        }

        if (path == "/customers/lookup.json")
        {
            var customer = _customers.FirstOrDefault(c => c.Reference == reference);
            return customer.Id == 0 ? Json(404, "") : Json(200, Customer(customer.Id, customer.Reference));
        }

        if (path == "/customers.json")
        {
            var added = (_customers.Count + 1, Field(body!, "customer", "reference").GetString()!);
            _customers.Add(added);
            return Json(201, Customer(added.Item1, added.Item2));
        }

        if (path == "/subscriptions/lookup.json")
        {
            var found = _subscriptions.FirstOrDefault(s => s.Reference == reference);
            return found.Id == 0 ? Json(404, "") : Json(200, Subscription(found));
        }

        if (path == "/subscriptions.json")
        {
            var added = (_subscriptions.Count + 1, Field(body!, "subscription", "customer_id").GetInt32(),
                Field(body!, "subscription", "reference").GetString()!, Field(body!, "subscription", "product_handle").GetString()!);
            _subscriptions.Add(added);
            if (DropNextCreate)
            {
                DropNextCreate = false;
                throw new HttpRequestException("connection reset");
            }

            return Json(201, Subscription(added));
        }

        var customerId = int.Parse(path.Split('/')[2]);
        return Json(200, $"[{string.Join(',', _subscriptions.Where(s => s.CustomerId == customerId).Select(Subscription))}]");
    }

    private static JsonElement Field(string json, string envelope, string name) =>
        JsonDocument.Parse(json).RootElement.GetProperty(envelope).GetProperty(name);

    private static string Product(string handle) =>
        $$$"""{"product":{"handle":"{{{handle}}}","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}""";

    private static string Customer(int id, string reference) =>
        $$$"""{"customer":{"id":{{{id}}},"reference":"{{{reference}}}"}}""";

    private static string Subscription((int Id, int CustomerId, string Reference, string Plan) s) =>
        $$$$"""
        {"subscription":{"id":{{{{s.Id}}}},"reference":"{{{{s.Reference}}}}","state":"active","product_price_in_cents":29900,"currency":"USD",
        "next_assessment_at":"2030-02-01T00:00:00Z","product":{"handle":"{{{{s.Plan}}}}","name":"Pro Plan","interval":1,"interval_unit":"month"}}}
        """;

    private static HttpResponseMessage Json(int status, string json) =>
        new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
