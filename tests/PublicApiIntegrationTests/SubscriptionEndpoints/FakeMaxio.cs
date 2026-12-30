using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for a Maxio site, plugged in as the SDK's HttpClient primary handler. It records every
/// request (method, path, body) so tests can assert what was sent — and how many times.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _sync = new();
    private int _nextCustomerId = 100;
    private int _nextSubscriptionId = 5000;

    public List<(string Name, string Handle, long PriceInCents)> Plans { get; } = new()
    {
        ("Pro Plan", "eshop-pro", 29900),
        ("Basic Plan", "basic-plan", 2900),
    };

    public bool? RelationshipInvoicing { get; set; } = true;
    public Dictionary<string, JsonObject> CustomersByReference { get; } = new();
    public Dictionary<int, JsonObject> Subscriptions { get; } = new();

    /// <summary>Lets a test answer (or fail) a request before the fake's normal behaviour runs. Return null to fall through.</summary>
    public Func<HttpRequestMessage, string?, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>Runs after the fake has applied a write, so a test can simulate "it landed, then the connection dropped".</summary>
    public Func<HttpRequestMessage, HttpResponseMessage, HttpResponseMessage>? AfterApply { get; set; }

    public ConcurrentQueue<(HttpMethod Method, string Path, string? Body, Uri Uri)> Requests { get; } = new();

    public int Count(HttpMethod method, string pathSuffix) =>
        Requests.Count(r => r.Method == method && r.Path.EndsWith(pathSuffix, StringComparison.Ordinal));

    public JsonObject AddSubscription(int customerId, string handle, string state = "active")
    {
        lock (_sync)
        {
            var id = _nextSubscriptionId++;
            var sub = NewSubscription(id, customerId, handle, state);
            Subscriptions[id] = sub;
            return sub;
        }
    }

    public int AddCustomer(string reference)
    {
        lock (_sync)
        {
            var id = _nextCustomerId++;
            CustomersByReference[reference] = new JsonObject
            {
                ["id"] = id, ["reference"] = reference, ["email"] = "x@example.com", ["first_name"] = "x", ["last_name"] = "y",
            };
            return id;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        Requests.Enqueue((request.Method, path, body, request.RequestUri));

        var intercepted = Intercept?.Invoke(request, body);
        if (intercepted is not null)
            return intercepted;

        HttpResponseMessage response;
        lock (_sync)
        {
            response = Handle(request.Method, path, request.RequestUri, body);
        }
        return AfterApply is null ? response : AfterApply(request, response);
    }

    private HttpResponseMessage Handle(HttpMethod method, string path, Uri uri, string? body)
    {
        var segments = path.Trim('/').Split('/');

        if (method == HttpMethod.Get && path == "/site.json")
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["relationship_invoicing_enabled"] = RelationshipInvoicing } });

        if (method == HttpMethod.Get && segments is ["product_families", _, "products.json"])
        {
            var page = int.Parse(QueryValue(uri, "page") ?? "1");
            var perPage = int.Parse(QueryValue(uri, "per_page") ?? "20");
            var items = Plans.Skip((page - 1) * perPage).Take(perPage).Select((p, i) => (JsonNode)new JsonObject
            {
                ["product"] = new JsonObject
                {
                    ["id"] = 1000 + i, ["handle"] = p.Handle, ["name"] = p.Name, ["price_in_cents"] = p.PriceInCents,
                    ["interval"] = 1, ["interval_unit"] = "month",
                },
            });
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()));
        }

        if (method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var reference = QueryValue(uri, "reference")!;
            return CustomersByReference.TryGetValue(reference, out var c)
                ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = c.DeepClone() })
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
        }

        if (method == HttpMethod.Post && path == "/customers.json")
        {
            var customer = JsonNode.Parse(body!)!["customer"]!.AsObject();
            var reference = customer["reference"]!.GetValue<string>();
            if (CustomersByReference.ContainsKey(reference))
                return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("Reference must be unique") });
            var id = _nextCustomerId++;
            var created = (JsonObject)customer.DeepClone();
            created["id"] = id;
            CustomersByReference[reference] = created;
            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = created.DeepClone() });
        }

        if (method == HttpMethod.Get && segments is ["customers", var cid, "subscriptions.json"])
        {
            var customerId = int.Parse(cid);
            var list = Subscriptions.Values.Where(s => s["customer"]!["id"]!.GetValue<int>() == customerId)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() });
            return Json(HttpStatusCode.OK, new JsonArray(list.ToArray()));
        }

        if (method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var sub = JsonNode.Parse(body!)!["subscription"]!;
            var created = NewSubscription(_nextSubscriptionId++, sub["customer_id"]!.GetValue<int>(), sub["product_handle"]!.GetValue<string>(), "active");
            Subscriptions[created["id"]!.GetValue<int>()] = created;
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
        }

        if (segments is ["subscriptions", var file] && file.EndsWith(".json"))
        {
            var id = int.Parse(file[..^5]);
            if (!Subscriptions.TryGetValue(id, out var sub))
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
            if (method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = sub.DeepClone() });
            if (method == HttpMethod.Delete)
            {
                if (sub["state"]!.GetValue<string>() == "canceled")
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") });
                sub["state"] = "canceled";
                sub["canceled_at"] = "2026-12-30T12:00:00-05:00";
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = sub.DeepClone() });
            }
        }

        if (method == HttpMethod.Post && segments is ["subscriptions", var sid, "migrations.json"])
        {
            var sub = Subscriptions[int.Parse(sid)];
            var handle = JsonNode.Parse(body!)!["migration"]!["product_handle"]!.GetValue<string>();
            var plan = Plans.Single(p => p.Handle == handle);
            sub["product"] = ProductJson(plan.Handle);
            sub["product_price_in_cents"] = plan.PriceInCents;
            return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = sub.DeepClone() });
        }

        return new HttpResponseMessage(HttpStatusCode.NotImplemented) { Content = new StringContent($"FakeMaxio: no route for {method} {path}") };
    }

    private JsonObject NewSubscription(int id, int customerId, string handle, string state)
    {
        var plan = Plans.Single(p => p.Handle == handle);
        return new JsonObject
        {
            ["id"] = id,
            ["state"] = state,
            ["currency"] = "USD",
            ["product_price_in_cents"] = plan.PriceInCents,
            ["next_assessment_at"] = "2027-01-30T12:00:00-05:00",
            ["product"] = ProductJson(handle),
            ["customer"] = new JsonObject { ["id"] = customerId },
        };
    }

    private JsonObject ProductJson(string handle)
    {
        var plan = Plans.Single(p => p.Handle == handle);
        return new JsonObject { ["id"] = 1, ["handle"] = plan.Handle, ["name"] = plan.Name, ["price_in_cents"] = plan.PriceInCents };
    }

    private static string? QueryValue(Uri uri, string key) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .Where(p => p[0] == key)
            .Select(p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : ""))
            .FirstOrDefault();

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
}
