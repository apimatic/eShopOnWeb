using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for the Maxio API, reproducing the behaviour observed on a sandbox site that this
/// integration depends on: unique references, single-use uniqueness tokens, and refusing cardless automatic signups.
/// </summary>
public class FakeMaxio
{
    public record Call(HttpMethod Method, Uri Uri, string? Authorization, JsonNode? Body);

    private readonly object _lock = new();
    private readonly HashSet<string> _usedTokens = new();
    private int _nextId = 1000;

    public List<Call> Calls { get; } = new();
    public List<JsonObject> Products { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();

    /// <summary>Answers a request instead of the fake; return null to let it through.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Before { get; set; }

    /// <summary>Replaces the response of a request the fake has already carried out; return null to keep it.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? After { get; set; }

    public int CountCalls(HttpMethod method, string pathSuffix) =>
        Calls.Count(call => call.Method == method && call.Uri.AbsolutePath.EndsWith(pathSuffix));

    public void AddProduct(string? handle, long priceInCents, bool requireCard = false, string? archivedAt = null) =>
        Products.Add(new JsonObject
        {
            ["id"] = _nextId++,
            ["name"] = $"Plan {handle}",
            ["handle"] = handle,
            ["description"] = "",
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = requireCard,
            ["archived_at"] = archivedAt
        });

    public HttpMessageHandler CreateHandler() => new Handler(this);

    private HttpResponseMessage Handle(HttpRequestMessage request, string? body)
    {
        lock (_lock)
        {
            var json = body is null ? null : JsonNode.Parse(body);
            Calls.Add(new Call(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), json));
            if (Before?.Invoke(request) is { } intercepted)
            {
                return intercepted;
            }

            var response = Respond(request, json);
            return After?.Invoke(request) ?? response;
        }
    }

    private HttpResponseMessage Respond(HttpRequestMessage request, JsonNode? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);

        if (request.Method == HttpMethod.Post && !_usedTokens.Add((string)body!["uniqueness_token"]!))
        {
            return Json(HttpStatusCode.Conflict, Errors("DuplicatePrevention::DuplicateSubmissionError"));
        }

        if (path.EndsWith("/site.json"))
        {
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["currency"] = "USD", ["relationship_invoicing_enabled"] = true }
            });
        }

        if (path.EndsWith("/product_families/handle:test-family/products.json"))
        {
            return Page("product", Products, query);
        }

        if (path.EndsWith("/customers/lookup.json"))
        {
            return Lookup("customer", Customers, query["reference"]);
        }

        if (path.EndsWith("/subscriptions/lookup.json"))
        {
            return Lookup("subscription", Subscriptions, query["reference"]);
        }

        if (Regex.Match(path, @"/customers/(\d+)/subscriptions\.json$") is { Success: true } match)
        {
            return Page("subscription", Subscriptions.Where(s => (int)s["customer_id"]! == int.Parse(match.Groups[1].Value)), query);
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
        {
            return Create("customer", Customers, (JsonObject)body!["customer"]!.DeepClone());
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            var subscription = (JsonObject)body!["subscription"]!.DeepClone();
            if ((string?)subscription["payment_collection_method"] != "remittance")
            {
                return Json(HttpStatusCode.UnprocessableEntity, Errors("No payment method was on file for the balance"));
            }

            var product = Products.Single(p => (string?)p["handle"] == (string?)subscription["product_handle"]);
            subscription["product"] = product.DeepClone();
            subscription["product_price_in_cents"] = product["price_in_cents"]!.DeepClone();
            subscription["state"] = "active";
            subscription["currency"] = "USD";
            subscription["next_assessment_at"] = "2027-01-31T16:17:02+05:00";
            subscription["created_at"] = "2026-12-31T16:17:02+05:00";
            return Create("subscription", Subscriptions, subscription);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage Create(string root, List<JsonObject> store, JsonObject item)
    {
        if (store.Any(existing => (string?)existing["reference"] == (string?)item["reference"]))
        {
            return Json(HttpStatusCode.UnprocessableEntity, Errors("Reference: must be unique - that value has been taken."));
        }

        item["id"] = _nextId++;
        store.Add(item);
        return Json(HttpStatusCode.Created, new JsonObject { [root] = item.DeepClone() });
    }

    private static HttpResponseMessage Lookup(string root, List<JsonObject> store, string? reference) =>
        store.SingleOrDefault(item => (string?)item["reference"] == reference) is { } found
            ? Json(HttpStatusCode.OK, new JsonObject { [root] = found.DeepClone() })
            : new HttpResponseMessage(HttpStatusCode.NotFound);

    private static HttpResponseMessage Page(string root, IEnumerable<JsonObject> items, System.Collections.Specialized.NameValueCollection query)
    {
        var size = int.Parse(query["per_page"] ?? "20");
        var page = items.Skip((int.Parse(query["page"] ?? "1") - 1) * size).Take(size);
        return Json(HttpStatusCode.OK, new JsonArray(page.Select(item => (JsonNode)new JsonObject { [root] = item.DeepClone() }).ToArray()));
    }

    private static JsonObject Errors(string message) => new() { ["errors"] = new JsonArray(message) };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private class Handler : HttpMessageHandler
    {
        private readonly FakeMaxio _maxio;

        public Handler(FakeMaxio maxio) => _maxio = maxio;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            await Task.Delay(5, cancellationToken); // let concurrent requests interleave
            return _maxio.Handle(request, body);
        }
    }
}
