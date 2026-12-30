using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests;

/// <summary>
/// An in-memory stand-in for the Maxio Advanced Billing HTTP API, plugged in under the SDK's HttpClient.
/// It speaks the wire shapes the SDK expects and records every request, so tests can assert what was sent.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _nextId = 1000;

    public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = new();
    public List<JsonObject> Products { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();

    /// <summary>Delay applied inside POST /subscriptions.json (widens race windows).</summary>
    public TimeSpan CreateSubscriptionDelay { get; set; }
    /// <summary>When set, POST /subscriptions.json commits the record and then fails the connection.</summary>
    public bool DropConnectionAfterCreateSubscription { get; set; }
    /// <summary>Runs just before POST /subscriptions.json is processed (e.g. another instance wins the race).</summary>
    public Action<JsonObject>? BeforeCreateSubscription { get; set; }
    /// <summary>When set, every products listing answers this status.</summary>
    public HttpStatusCode? ProductsStatus { get; set; }

    public void Reset()
    {
        lock (_gate)
        {
            Requests.Clear();
            Customers.Clear();
            Subscriptions.Clear();
            Products.Clear();
            Products.Add(Product(1, "eshop-pro", "Pro Plan", 29900));
            Products.Add(Product(2, "basic-plan", "Basic Plan", 2900));
            var archived = Product(3, "old-plan", "Old Plan", 100);
            archived["archived_at"] = "2024-01-01T00:00:00Z";
            Products.Add(archived);
            CreateSubscriptionDelay = TimeSpan.Zero;
            DropConnectionAfterCreateSubscription = false;
            BeforeCreateSubscription = null;
            ProductsStatus = null;
        }
    }

    public int Count(HttpMethod method, string pathPrefix)
    {
        lock (_gate)
        {
            return Requests.Count(r => r.Method == method && r.Uri.AbsolutePath.StartsWith(pathPrefix, StringComparison.Ordinal));
        }
    }

    public IReadOnlyList<string?> Bodies(HttpMethod method, string path)
    {
        lock (_gate)
        {
            return Requests.Where(r => r.Method == method && r.Uri.AbsolutePath == path).Select(r => r.Body).ToList();
        }
    }

    public JsonObject AddSubscription(int customerId, string customerReference, string productHandle, string state = "active", string? reference = null)
    {
        lock (_gate)
        {
            var product = Products.First(p => (string?)p["handle"] == productHandle);
            var subscription = new JsonObject
            {
                ["id"] = _nextId++,
                ["state"] = state,
                ["reference"] = reference,
                ["product"] = product.DeepClone(),
                ["product_price_in_cents"] = product["price_in_cents"]!.DeepClone(),
                ["currency"] = "USD",
                ["current_period_ends_at"] = "2030-02-01T00:00:00-05:00",
                ["created_at"] = "2030-01-01T00:00:00-05:00",
                ["customer"] = new JsonObject { ["id"] = customerId, ["reference"] = customerReference },
            };
            Subscriptions.Add(subscription);
            return subscription;
        }
    }

    public JsonObject AddCustomer(string reference)
    {
        lock (_gate)
        {
            var customer = new JsonObject { ["id"] = _nextId++, ["reference"] = reference, ["email"] = "x@example.com" };
            Customers.Add(customer);
            return customer;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add((request.Method, request.RequestUri!, body));
        }

        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var method = request.Method;

        if (method == HttpMethod.Get && path == "/site.json")
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["relationship_invoicing_enabled"] = true } });

        if (method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal) && path.EndsWith("/products.json", StringComparison.Ordinal))
        {
            if (ProductsStatus is { } status)
                return Json(status, new JsonObject { ["errors"] = new JsonArray("boom") });
            if (path != "/product_families/handle%3Aeshop-subscribe/products.json" && path != "/product_families/handle:eshop-subscribe/products.json")
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("\"Not Found\"", Encoding.UTF8, "application/json") };
            lock (_gate)
            {
                var page = query["page"] == "1" ? Products.Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() }).ToArray() : Array.Empty<JsonNode>();
                return Json(HttpStatusCode.OK, new JsonArray(page));
            }
        }

        if (method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            lock (_gate)
            {
                var customer = Customers.FirstOrDefault(c => (string?)c["reference"] == query["reference"]);
                return customer is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() });
            }
        }

        if (method == HttpMethod.Post && path == "/customers.json")
        {
            var input = JsonNode.Parse(body!)!["customer"]!.AsObject();
            lock (_gate)
            {
                if (Customers.Any(c => (string?)c["reference"] == (string?)input["reference"]))
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("Reference must be unique") });
                var customer = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["reference"] = input["reference"]?.DeepClone(),
                    ["email"] = input["email"]?.DeepClone(),
                    ["first_name"] = input["first_name"]?.DeepClone(),
                    ["last_name"] = input["last_name"]?.DeepClone(),
                };
                Customers.Add(customer);
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
            }
        }

        if (method == HttpMethod.Get && path == "/subscriptions.json")
        {
            lock (_gate)
            {
                var customerId = int.Parse(query["customer_id"]!);
                var page = query["page"] == "1"
                    ? Subscriptions.Where(s => (int)s["customer"]!["id"]! == customerId).Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray()
                    : Array.Empty<JsonNode>();
                return Json(HttpStatusCode.OK, new JsonArray(page));
            }
        }

        if (method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            lock (_gate)
            {
                var subscription = Subscriptions.FirstOrDefault(s => (string?)s["reference"] == query["reference"]);
                return subscription is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() });
            }
        }

        if (method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var input = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            BeforeCreateSubscription?.Invoke(input);
            if (CreateSubscriptionDelay > TimeSpan.Zero)
                await Task.Delay(CreateSubscriptionDelay, cancellationToken);
            JsonObject created;
            lock (_gate)
            {
                if (input["reference"] is { } reference && Subscriptions.Any(s => (string?)s["reference"] == (string?)reference))
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("Reference has already been taken") });
                var customer = Customers.First(c => (int)c["id"]! == (int)input["customer_id"]!);
                created = AddSubscription((int)customer["id"]!, (string)customer["reference"]!, (string)input["product_handle"]!, reference: (string?)input["reference"]);
            }
            if (DropConnectionAfterCreateSubscription)
                throw new HttpRequestException("connection reset after the provider committed");
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
        }

        if (path.StartsWith("/subscriptions/", StringComparison.Ordinal) && path.EndsWith(".json", StringComparison.Ordinal)
            && int.TryParse(path["/subscriptions/".Length..^".json".Length], out var id))
        {
            lock (_gate)
            {
                var subscription = Subscriptions.FirstOrDefault(s => (int)s["id"]! == id);
                if (subscription is null)
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                if (method == HttpMethod.Put)
                {
                    var handle = (string)JsonNode.Parse(body!)!["subscription"]!["product_handle"]!;
                    var product = Products.First(p => (string?)p["handle"] == handle);
                    subscription["product"] = product.DeepClone();
                    subscription["product_price_in_cents"] = product["price_in_cents"]!.DeepClone();
                }
                else if (method == HttpMethod.Delete)
                {
                    if ((string?)subscription["state"] == "canceled")
                        return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") });
                    subscription["state"] = "canceled";
                    subscription["canceled_at"] = "2030-01-15T00:00:00-05:00";
                }
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() });
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotImplemented) { Content = new StringContent($"FakeMaxio: unhandled {method} {path}") };
    }

    private static JsonObject Product(int id, string handle, string name, long priceInCents) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
}
