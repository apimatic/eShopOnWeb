using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for the Maxio Advanced Billing endpoints the integration uses, plugged in under the
/// SDK's HttpClient so the real endpoints, service and SDK run end to end with no network.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _nextId = 1000;

    public record Plan(int Id, string Handle, string Name, long PriceInCents);
    public record Customer(int Id, string Reference, string Email);
    public sealed class Sub
    {
        public int Id { get; init; }
        public int CustomerId { get; init; }
        public string State { get; set; } = "active";
        public Plan Plan { get; set; } = null!;
        public string? CollectionMethod { get; init; }
    }

    public List<Plan> Plans { get; } = new()
    {
        new(1, "eshop-pro", "Pro Plan", 29900),
        new(2, "basic-plan", "Basic Plan", 2900),
    };

    public bool RelationshipInvoicing { get; set; } = true;
    public Dictionary<string, Customer> Customers { get; } = new();
    public Dictionary<int, Sub> Subscriptions { get; } = new();

    /// <summary>Every request received, as "METHOD /path".</summary>
    public List<string> Requests { get; } = new();
    public List<string> Bodies { get; } = new();

    /// <summary>Fault injection: return a response to short-circuit a request, or null to serve it normally.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

    /// <summary>Fault injection: when true for a request, serve it (apply the change) and then drop the connection.</summary>
    public Func<HttpRequestMessage, bool>? DropAfterApplying { get; set; }

    public int Count(string methodAndPath) => Requests.Count(r => r == methodAndPath);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            Bodies.Add(body ?? string.Empty);

            if (Override?.Invoke(request) is { } overridden)
            {
                return overridden;
            }

            var response = Serve(request, body);
            if (DropAfterApplying?.Invoke(request) == true)
            {
                throw new HttpRequestException("connection reset (simulated)");
            }

            return response;
        }
    }

    private HttpResponseMessage Serve(HttpRequestMessage request, string? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var method = request.Method;
        Match m;

        if (method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site", ["relationship_invoicing_enabled"] = RelationshipInvoicing },
            });
        }

        if (method == HttpMethod.Get && Uri.UnescapeDataString(path) == "/product_families/handle:test-family/products.json")
        {
            return Json(HttpStatusCode.OK, new JsonArray(Plans.Select(p => (JsonNode)new JsonObject { ["product"] = PlanJson(p) }).ToArray()));
        }

        if (method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var reference = Uri.UnescapeDataString(request.RequestUri.Query.Split("reference=")[1].Split('&')[0]);
            return Customers.TryGetValue(reference, out var c)
                ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = CustomerJson(c) })
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
        }

        if (method == HttpMethod.Post && path == "/customers.json")
        {
            var customer = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string)customer["reference"]!;
            if (Customers.ContainsKey(reference))
            {
                return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("Reference has already been taken.") });
            }

            var created = new Customer(++_nextId, reference, (string)customer["email"]!);
            Customers[reference] = created;
            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = CustomerJson(created) });
        }

        if (method == HttpMethod.Get && (m = Regex.Match(path, @"^/customers/(\d+)/subscriptions\.json$")).Success)
        {
            var customerId = int.Parse(m.Groups[1].Value);
            return Json(HttpStatusCode.OK, new JsonArray(Subscriptions.Values.Where(s => s.CustomerId == customerId)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = SubJson(s) }).ToArray()));
        }

        if (method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var sub = JsonNode.Parse(body!)!["subscription"]!;
            var plan = Plans.Single(p => p.Handle == (string)sub["product_handle"]!);
            var created = new Sub
            {
                Id = ++_nextId,
                CustomerId = (int)sub["customer_id"]!,
                Plan = plan,
                CollectionMethod = (string?)sub["payment_collection_method"],
            };
            Subscriptions[created.Id] = created;
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = SubJson(created) });
        }

        if ((m = Regex.Match(path, @"^/subscriptions/(\d+)\.json$")).Success)
        {
            if (!Subscriptions.TryGetValue(int.Parse(m.Groups[1].Value), out var s))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };
            }

            if (method == HttpMethod.Delete)
            {
                if (s.State == "canceled")
                {
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled.") });
                }

                s.State = "canceled";
            }

            return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubJson(s) });
        }

        if (method == HttpMethod.Post && (m = Regex.Match(path, @"^/subscriptions/(\d+)/migrations\.json$")).Success)
        {
            var s = Subscriptions[int.Parse(m.Groups[1].Value)];
            var handle = (string)JsonNode.Parse(body!)!["migration"]!["product_handle"]!;
            s.Plan = Plans.Single(p => p.Handle == handle);
            return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubJson(s) });
        }

        return new HttpResponseMessage(HttpStatusCode.NotImplemented) { Content = new StringContent($"FakeMaxio: no route for {method} {path}") };
    }

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    private static JsonObject PlanJson(Plan p) => new()
    {
        ["id"] = p.Id, ["handle"] = p.Handle, ["name"] = p.Name, ["price_in_cents"] = p.PriceInCents,
        ["interval"] = 1, ["interval_unit"] = "month",
    };

    private static JsonObject CustomerJson(Customer c) => new() { ["id"] = c.Id, ["reference"] = c.Reference, ["email"] = c.Email };

    private JsonObject SubJson(Sub s) => new()
    {
        ["id"] = s.Id,
        ["state"] = s.State,
        ["currency"] = "USD",
        ["product_price_in_cents"] = s.Plan.PriceInCents,
        ["current_period_ends_at"] = "2027-01-30T00:00:00Z",
        ["created_at"] = "2026-12-30T00:00:00Z",
        ["canceled_at"] = s.State == "canceled" ? "2026-12-31T00:00:00Z" : null,
        ["product"] = PlanJson(s.Plan),
        ["customer"] = CustomerJson(Customers.Values.Single(c => c.Id == s.CustomerId)),
    };

    public static string ReadJsonString(string json, params string[] path)
    {
        JsonElement e = JsonDocument.Parse(json).RootElement;
        foreach (var p in path)
        {
            e = e.GetProperty(p);
        }

        return e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText();
    }
}
