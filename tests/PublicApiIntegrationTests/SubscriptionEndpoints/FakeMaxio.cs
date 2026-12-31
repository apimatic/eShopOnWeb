using System;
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
/// Stands in for Maxio at the HTTP level, mimicking the behaviour observed on a sandbox site:
/// references are unique, a signup is visible as "pending" before it completes, and paid plans need
/// either a payment method or "remittance" collection.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();

    public List<JsonObject> Products { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>Lets a test answer a request itself; return null for the normal behaviour.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    public void AddPlan(string? handle, long priceInCents) =>
        Products.Add(new JsonObject
        {
            ["name"] = $"{handle} plan",
            ["handle"] = handle,
            ["description"] = "",
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["archived_at"] = null
        });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            Requests.Add(request);
        }

        if (Intercept(request) is { } response)
        {
            response.RequestMessage = request;
            return response;
        }

        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var path = request.RequestUri.AbsolutePath;

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            return await CreateSubscriptionAsync(body!["subscription"]!);
        }

        lock (_lock)
        {
            return (request.Method.Method, path) switch
            {
                ("GET", "/site.json") => Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR" } }),
                ("GET", "/product_families/handle:test-family/products.json") => Page(Products, "product", query),
                ("GET", "/customers/lookup.json") => Lookup(Customers, "customer", query),
                ("POST", "/customers.json") => CreateCustomer(body!["customer"]!),
                ("GET", "/subscriptions/lookup.json") => Lookup(Subscriptions, "subscription", query),
                ("GET", var p) when p.StartsWith("/customers/") => Page(
                    Subscriptions.Where(s => p == $"/customers/{s["customer_id"]}/subscriptions.json"), "subscription", query),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }
    }

    private HttpResponseMessage CreateCustomer(JsonNode customer)
    {
        if (IsTaken(Customers, customer))
        {
            return Rejected("Reference: must be unique - that value has been taken.");
        }

        var created = (JsonObject)customer.DeepClone();
        created["id"] = 100 + Customers.Count;
        Customers.Add(created);
        return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = created.DeepClone() });
    }

    private async Task<HttpResponseMessage> CreateSubscriptionAsync(JsonNode subscription)
    {
        JsonObject created;
        lock (_lock)
        {
            if (IsTaken(Subscriptions, subscription))
            {
                return Rejected("Reference: must be unique - that value has been taken.");
            }

            if ((string?)subscription["payment_collection_method"] != "remittance")
            {
                return Rejected("No payment method was on file for the balance");
            }

            var product = Products.Single(p => (string?)p["handle"] == (string?)subscription["product_handle"]);
            created = new JsonObject
            {
                ["id"] = 200 + Subscriptions.Count,
                ["customer_id"] = (long)subscription["customer_id"]!,
                ["reference"] = (string?)subscription["reference"],
                ["state"] = "pending",
                ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                ["currency"] = "EUR",
                ["next_assessment_at"] = "2030-02-01T10:00:00+05:00",
                ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
                ["cancel_at_end_of_period"] = false,
                ["product"] = product.DeepClone()
            };
            Subscriptions.Add(created);
        }

        await Task.Delay(300);

        lock (_lock)
        {
            created["state"] = "active";
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
        }
    }

    private static bool IsTaken(IEnumerable<JsonObject> resources, JsonNode candidate) =>
        resources.Any(r => (string?)r["reference"] == (string?)candidate["reference"]);

    private static HttpResponseMessage Lookup(IEnumerable<JsonObject> resources, string type, System.Collections.Specialized.NameValueCollection query)
    {
        var match = resources.SingleOrDefault(r => (string?)r["reference"] == query["reference"]);
        return match is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Json(HttpStatusCode.OK, new JsonObject { [type] = match.DeepClone() });
    }

    private static HttpResponseMessage Page(IEnumerable<JsonObject> resources, string type, System.Collections.Specialized.NameValueCollection query)
    {
        var size = int.Parse(query["per_page"] ?? "20");
        var page = resources.Skip((int.Parse(query["page"] ?? "1") - 1) * size).Take(size);
        return Json(HttpStatusCode.OK, new JsonArray(page.Select(r => (JsonNode)new JsonObject { [type] = r.DeepClone() }).ToArray()));
    }

    private static HttpResponseMessage Rejected(string error) =>
        Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(error) });

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
