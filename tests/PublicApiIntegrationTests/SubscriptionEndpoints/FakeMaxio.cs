using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Stands in for the Maxio API, reproducing the behaviour the integration relies on: unique references, uniqueness
/// tokens, paging and 404s for failed lookups.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private readonly HashSet<string> _tokens = new();

    public List<JsonObject> Products { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<string> Requests { get; } = new();

    /// <summary>When it returns a response, that is sent after the request has been processed.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Interfere { get; set; } = _ => null;

    public FakeMaxio AddProduct(string handle, long cents, bool requireCreditCard = false, string? archivedAt = null)
    {
        Products.Add(new JsonObject
        {
            ["handle"] = handle, ["name"] = handle + " plan", ["price_in_cents"] = cents, ["interval"] = 1, ["interval_unit"] = "month",
            ["require_credit_card"] = requireCreditCard, ["archived_at"] = archivedAt
        });
        return this;
    }

    // SocketsHttpHandler is shared by all clients and never disposed by them; behave the same.
    protected override void Dispose(bool disposing) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Delay(20, cancellationToken);
        lock (_lock)
        {
            Requests.Add($"{request.Method} {request.RequestUri}");
            if (request.Headers.Authorization?.ToString() != "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")))
            {
                return Respond(HttpStatusCode.Unauthorized, null);
            }

            var response = Process(request, body);
            return Interfere(request) ?? response;
        }
    }

    private HttpResponseMessage Process(HttpRequestMessage request, JsonNode? body)
    {
        var uri = request.RequestUri!;
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var path = Uri.UnescapeDataString(uri.AbsolutePath);

        if (request.Method == HttpMethod.Post)
        {
            if (!_tokens.Add((string)body!["uniqueness_token"]!))
            {
                return Errors(HttpStatusCode.Conflict, "DuplicatePrevention::DuplicateSubmissionError");
            }
            return path switch
            {
                "/api/customers.json" => Create(Customers, "customer", body["customer"]!.DeepClone().AsObject()),
                "/api/subscriptions.json" => CreateSubscription(body["subscription"]!),
                _ => Respond(HttpStatusCode.NotFound, null)
            };
        }

        return path switch
        {
            "/api/site.json" => Respond(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR" } }),
            "/api/product_families/handle:test-family/products.json" => Page(Products, "product", query),
            "/api/customers/lookup.json" => Lookup(Customers, "customer", query["reference"]),
            "/api/subscriptions/lookup.json" => Lookup(Subscriptions, "subscription", query["reference"]),
            _ when path.StartsWith("/api/customers/") && path.EndsWith("/subscriptions.json") =>
                Page(Subscriptions.Where(s => path == $"/api/customers/{s["customer_id"]}/subscriptions.json"), "subscription", query),
            _ => Respond(HttpStatusCode.NotFound, null)
        };
    }

    private HttpResponseMessage CreateSubscription(JsonNode input)
    {
        if ((string?)input["payment_collection_method"] != "remittance")
        {
            return Errors(HttpStatusCode.UnprocessableEntity, "No payment method was on file for the balance");
        }
        var product = Products.Single(p => (string?)p["handle"] == (string?)input["product_handle"]);
        return Create(Subscriptions, "subscription", new JsonObject
        {
            ["state"] = "active", ["reference"] = (string?)input["reference"], ["customer_id"] = (long)input["customer_id"]!,
            ["product_price_in_cents"] = (long)product["price_in_cents"]!, ["currency"] = "EUR", ["created_at"] = "2026-01-31T10:00:00+05:00",
            ["next_assessment_at"] = "2026-02-28T10:00:00+05:00", ["cancel_at_end_of_period"] = false, ["product"] = product.DeepClone()
        });
    }

    private static HttpResponseMessage Create(List<JsonObject> records, string root, JsonObject record)
    {
        if (records.Any(r => (string?)r["reference"] == (string?)record["reference"]))
        {
            return Errors(HttpStatusCode.UnprocessableEntity, "Reference: must be unique - that value has been taken.");
        }
        record["id"] = 1000 + records.Count;
        records.Add(record);
        return Respond(HttpStatusCode.Created, new JsonObject { [root] = record.DeepClone() });
    }

    private static HttpResponseMessage Lookup(List<JsonObject> records, string root, string? reference) =>
        records.SingleOrDefault(r => (string?)r["reference"] == reference) is { } record
            ? Respond(HttpStatusCode.OK, new JsonObject { [root] = record.DeepClone() })
            : Respond(HttpStatusCode.NotFound, null);

    private static HttpResponseMessage Page(IEnumerable<JsonObject> records, string root, System.Collections.Specialized.NameValueCollection query)
    {
        var size = int.Parse(query["per_page"] ?? "20");
        var page = records.Skip((int.Parse(query["page"] ?? "1") - 1) * size).Take(size);
        return Respond(HttpStatusCode.OK, new JsonArray(page.Select(r => (JsonNode)new JsonObject { [root] = r.DeepClone() }).ToArray()));
    }

    public static HttpResponseMessage Errors(HttpStatusCode status, string error) => Respond(status, new JsonObject { ["errors"] = new JsonArray(error) });

    private static HttpResponseMessage Respond(HttpStatusCode status, JsonNode? body) =>
        new(status) { Content = new StringContent(body?.ToJsonString() ?? "", Encoding.UTF8, "application/json") };
}
