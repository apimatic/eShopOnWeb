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
/// An in-memory stand-in for the part of the Maxio API that the app uses, following maxio-spec and including
/// the uniqueness of references.
/// </summary>
internal class FakeMaxio : HttpMessageHandler
{
    public const string FAMILY = "test-family";

    private long _nextId = 1000;

    public List<JsonObject> Products { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<(HttpMethod Method, Uri Uri, string? Authorization)> Requests { get; } = new();

    /// <summary>Runs ahead of every request; a non-null result replaces the regular response.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>Runs right before a subscription is created, for example to let a competing request win.</summary>
    public Action<JsonObject>? BeforeCreateSubscription { get; set; }

    /// <summary>When set, creations take effect but the caller gets this status, as with a lost response.</summary>
    public HttpStatusCode? LoseCreateResponsesWith { get; set; }

    public FakeMaxio()
    {
        AddProduct("pro", "Pro", 29900);
        AddProduct("basic", "Basic", 2900);
        AddProduct("card-only", "Card only", 500, requireCreditCard: true);
    }

    public JsonObject AddProduct(string? handle, string name, long priceInCents, bool requireCreditCard = false)
    {
        var product = new JsonObject
        {
            ["id"] = _nextId++,
            ["name"] = name,
            ["handle"] = handle,
            ["description"] = null,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = requireCreditCard
        };
        Products.Add(product);
        return product;
    }

    public JsonObject AddSubscription(JsonObject request)
    {
        var product = Products.Single(p => (string?)p["handle"] == (string?)request["product_handle"]);
        var subscription = new JsonObject
        {
            ["id"] = _nextId++,
            ["state"] = "active",
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["current_period_ends_at"] = "2030-02-01T03:00:00+05:00",
            ["next_assessment_at"] = "2030-02-01T03:00:00+05:00",
            ["created_at"] = "2030-01-01T03:00:00+05:00",
            ["cancel_at_end_of_period"] = false,
            ["currency"] = "EUR",
            ["reference"] = (string?)request["reference"],
            ["payment_collection_method"] = (string?)request["payment_collection_method"],
            ["customer"] = new JsonObject { ["id"] = (long)request["customer_id"]! },
            ["product"] = product.DeepClone()
        };
        Subscriptions.Add(subscription);
        return subscription;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Yield();

        lock (Requests)
        {
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString()));
            return Intercept?.Invoke(request) ?? Handle(request.Method, request.RequestUri!, body);
        }
    }

    private HttpResponseMessage Handle(HttpMethod method, Uri uri, JsonNode? body)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        var resource = path[(path.IndexOf("/api/", StringComparison.Ordinal) + 5)..];

        if (method == HttpMethod.Post)
        {
            return resource switch
            {
                "customers.json" => Create("customer", Customers, body!, customer =>
                {
                    var created = (JsonObject)customer.DeepClone();
                    created["id"] = _nextId++;
                    Customers.Add(created);
                    return created;
                }),
                "subscriptions.json" => Create("subscription", Subscriptions, body!, subscription => AddSubscription(subscription)),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }

        if (resource.StartsWith("customers/") && resource.EndsWith("/subscriptions.json"))
        {
            var customerId = long.Parse(resource.Split('/')[1]);
            return List("subscription", Subscriptions.Where(s => (long)s["customer"]!["id"]! == customerId));
        }

        return resource switch
        {
            "site.json" => Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR" } }),
            $"product_families/handle:{FAMILY}/products.json" => List("product",
                Products.Skip((int.Parse(query["page"]!) - 1) * int.Parse(query["per_page"]!)).Take(int.Parse(query["per_page"]!))),
            "customers/lookup.json" => Find("customer", Customers, query["reference"]),
            "subscriptions/lookup.json" => Find("subscription", Subscriptions, query["reference"]),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        };
    }

    private HttpResponseMessage Create(string name, List<JsonObject> existing, JsonNode body, Func<JsonObject, JsonObject> create)
    {
        var item = body[name]!.AsObject();
        if (name == "subscription")
        {
            BeforeCreateSubscription?.Invoke(item);
        }

        if (existing.Any(e => (string?)e["reference"] == (string?)item["reference"]))
        {
            return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
        }

        var created = create(item);
        return LoseCreateResponsesWith is { } status
            ? new HttpResponseMessage(status)
            : Json(HttpStatusCode.Created, new JsonObject { [name] = created.DeepClone() });
    }

    private static HttpResponseMessage Find(string name, IEnumerable<JsonObject> items, string? reference)
    {
        var item = items.FirstOrDefault(i => (string?)i["reference"] == reference);
        return item == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(HttpStatusCode.OK, new JsonObject { [name] = item.DeepClone() });
    }

    private static HttpResponseMessage List(string name, IEnumerable<JsonObject> items)
        => Json(HttpStatusCode.OK, new JsonArray(items.Select(i => (JsonNode)new JsonObject { [name] = i.DeepClone() }).ToArray()));

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode body)
        => new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
