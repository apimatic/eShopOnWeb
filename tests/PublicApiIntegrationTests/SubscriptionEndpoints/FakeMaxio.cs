using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for the Maxio API, reproducing the behaviours observed on a real sandbox that the
/// integration depends on: references are unique (even after cancellation), lists are paged, and signups
/// without a payment method succeed only under remittance collection.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private long _nextId = 1000;

    public List<JsonObject> Products { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();

    /// <summary>Return a response to replace the normal handling of a request, or null to handle it normally.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    /// <summary>As <see cref="Intercept"/>, but runs after the request has taken effect.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> InterceptResponse { get; set; } = _ => null;

    public FakeMaxio()
    {
        AddProduct("gold", "Gold", 29900);
        AddProduct("silver", "Silver", 2900);
        AddProduct("card-only", "Card only", 500, requireCard: true);
    }

    public void AddProduct(string? handle, string name, long cents, bool requireCard = false) => Products.Add(new JsonObject
    {
        ["id"] = ++_nextId, ["name"] = name, ["handle"] = handle, ["description"] = null, ["price_in_cents"] = cents,
        ["interval"] = 1, ["interval_unit"] = "month", ["initial_charge_in_cents"] = null, ["trial_interval"] = null,
        ["require_credit_card"] = requireCard, ["archived_at"] = null
    });

    public int Count(HttpMethod method, string path) => Requests.Count(r => r.Method == method && r.RequestUri!.AbsolutePath.EndsWith(path));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(request);
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Delay(20, cancellationToken);

        if (Intercept(request) is { } intercepted)
        {
            return intercepted;
        }

        lock (_gate)
        {
            var response = Handle(request, body);
            return InterceptResponse(request) ?? response;
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, JsonNode? body)
    {
        // The tests configure a base address of http://maxio.test/base
        var path = request.RequestUri!.AbsolutePath.Replace("/base/", "");
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

        switch (request.Method.Method, path)
        {
            case ("GET", "site.json"):
                return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR" } });
            case ("GET", "product_families/handle:family/products.json"):
                return Page(Products, "product", query);
            case ("GET", "customers/lookup.json"):
                return Single(Customers, "customer", query["reference"]);
            case ("GET", "subscriptions/lookup.json"):
                return Single(Subscriptions, "subscription", query["reference"]);
            case ("POST", "customers.json"):
                return Create(Customers, "customer", body!["customer"]!.DeepClone().AsObject());
            case ("POST", "subscriptions.json"):
                return CreateSubscription(body!["subscription"]!.AsObject());
        }

        if (path.StartsWith("customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = long.Parse(path.Split('/')[1]);
            return Page(Subscriptions.Where(s => (long)s["customer_id"]! == customerId).Reverse(), "subscription", query);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage CreateSubscription(JsonObject input)
    {
        var product = Products.FirstOrDefault(p => (string?)p["handle"] == (string?)input["product_handle"]);
        if (product is null)
        {
            return Errors("Product does not exist for this site.");
        }
        if ((string?)input["payment_collection_method"] != "remittance")
        {
            return Errors("No payment method was on file for the balance");
        }

        return Create(Subscriptions, "subscription", new JsonObject
        {
            ["customer_id"] = (long)input["customer_id"]!, ["reference"] = (string?)input["reference"], ["state"] = "active",
            ["currency"] = "EUR", ["product_price_in_cents"] = (long)product["price_in_cents"]!, ["cancel_at_end_of_period"] = false,
            ["next_assessment_at"] = "2030-02-01T05:00:00+05:00", ["current_period_ends_at"] = "2030-02-01T05:00:00+05:00",
            ["created_at"] = "2030-01-01T05:00:00+05:00", ["product"] = product.DeepClone()
        });
    }

    private HttpResponseMessage Create(List<JsonObject> store, string root, JsonObject item)
    {
        if (store.Any(x => (string?)x["reference"] == (string?)item["reference"]))
        {
            return Errors("Reference: must be unique - that value has been taken.");
        }

        item["id"] = ++_nextId;
        store.Add(item);
        return Json(HttpStatusCode.Created, new JsonObject { [root] = item.DeepClone() });
    }

    private static HttpResponseMessage Single(IEnumerable<JsonObject> store, string root, string? reference) =>
        store.FirstOrDefault(x => (string?)x["reference"] == reference) is { } found
            ? Json(HttpStatusCode.OK, new JsonObject { [root] = found.DeepClone() })
            : new HttpResponseMessage(HttpStatusCode.NotFound);

    private static HttpResponseMessage Page(IEnumerable<JsonObject> items, string root, System.Collections.Specialized.NameValueCollection query)
    {
        var size = int.Parse(query["per_page"] ?? "20");
        var page = int.Parse(query["page"] ?? "1");
        return Json(HttpStatusCode.OK, new JsonArray(items.Skip((page - 1) * size).Take(size)
            .Select(i => (JsonNode)new JsonObject { [root] = i.DeepClone() }).ToArray()));
    }

    public static HttpResponseMessage Errors(string error) =>
        Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(error) });

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
