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
/// A stateful stand-in for the Maxio API, plugged in as the primary handler of the SDK's named HttpClient.
/// It records every request and can inject faults on the next matching call.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public enum Fault
    {
        /// <summary>The provider acts, then the connection drops before the answer arrives.</summary>
        DropAfterActing,

        /// <summary>The connection drops before the provider acts.</summary>
        DropBeforeActing,

        /// <summary>The provider answers 503 without acting.</summary>
        ServiceUnavailable,

        /// <summary>The provider answers 500 without acting.</summary>
        InternalServerError,

        /// <summary>The provider refuses with 422 and an errors list.</summary>
        Unprocessable,
    }

    private readonly object _gate = new();
    private readonly List<JsonObject> _products = new();
    private readonly Dictionary<int, JsonObject> _customers = new();
    private readonly Dictionary<int, JsonObject> _subscriptions = new();
    private readonly Dictionary<string, Fault> _faults = new();
    private int _nextId = 1000;

    public FakeMaxio(string familyHandle = "test-family", bool relationshipInvoicing = true)
    {
        FamilyHandle = familyHandle;
        RelationshipInvoicing = relationshipInvoicing;
        AddProduct("pro", "Pro", 29900);
        AddProduct("basic", "Basic", 2900);
        AddProduct("retired", "Retired", 100, archived: true);
    }

    public string FamilyHandle { get; }

    public bool RelationshipInvoicing { get; }

    public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

    public List<string> Hosts { get; } = new();

    public int Count(HttpMethod method, string pathPattern)
    {
        lock (_gate)
        {
            return Requests.Count(r => r.Method == method && Regex.IsMatch(r.Path, pathPattern));
        }
    }

    public int CustomerCount { get { lock (_gate) { return _customers.Count; } } }

    public IReadOnlyList<JsonObject> SubscriptionsFor(string reference)
    {
        lock (_gate)
        {
            var customer = _customers.Values.FirstOrDefault(c => (string?)c["reference"] == reference);
            return customer is null
                ? Array.Empty<JsonObject>()
                : _subscriptions.Values.Where(s => (int)s["customer"]!["id"]! == (int)customer["id"]!).ToList();
        }
    }

    /// <summary>Injects a fault on the next request whose "METHOD path" matches the key, e.g. "POST /subscriptions.json".</summary>
    public void FailNext(string methodAndPath, Fault fault)
    {
        lock (_gate)
        {
            _faults[methodAndPath] = fault;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var key = $"{request.Method.Method} {path}";

        // Widen the race window so concurrent copies genuinely overlap.
        await Task.Delay(20, cancellationToken);

        lock (_gate)
        {
            Requests.Add((request.Method, path, body));
            Hosts.Add(request.RequestUri!.Host);

            Fault? fault = _faults.Remove(key, out var f) ? f : null;
            switch (fault)
            {
                case Fault.DropBeforeActing:
                    throw new HttpRequestException("connection reset (injected)");
                case Fault.ServiceUnavailable:
                    return Json(HttpStatusCode.ServiceUnavailable, new JsonObject { ["errors"] = new JsonArray("down") });
                case Fault.InternalServerError:
                    return Json(HttpStatusCode.InternalServerError, new JsonObject { ["errors"] = new JsonArray("boom") });
                case Fault.Unprocessable:
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Injected refusal") });
            }

            var response = Route(request, path, body);
            if (fault == Fault.DropAfterActing)
            {
                throw new HttpRequestException("connection reset after the provider acted (injected)");
            }

            return response;
        }
    }

    private HttpResponseMessage Route(HttpRequestMessage request, string path, string? body)
    {
        var method = request.Method;
        Match m;

        if (method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site", ["relationship_invoicing_enabled"] = RelationshipInvoicing },
            });
        }

        if (method == HttpMethod.Get && path == $"/product_families/handle:{FamilyHandle}/products.json")
        {
            var page = int.Parse(QueryValue(request, "page") ?? "1");
            var perPage = int.Parse(QueryValue(request, "per_page") ?? "20");
            var archived = QueryValue(request, "include_archived") == "true";
            var items = _products.Where(p => archived || p["archived_at"] is null)
                .Skip((page - 1) * perPage).Take(perPage)
                .Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() });
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()));
        }

        if (method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal))
        {
            return Text(HttpStatusCode.NotFound, "\"A valid product_family_id is required\"");
        }

        if (method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var reference = QueryValue(request, "reference");
            var customer = _customers.Values.FirstOrDefault(c => (string?)c["reference"] == reference);
            return customer is null
                ? Text(HttpStatusCode.NotFound, "")
                : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() });
        }

        if (method == HttpMethod.Post && path == "/customers.json")
        {
            var input = JsonNode.Parse(body!)!["customer"]!.AsObject();
            var reference = (string?)input["reference"];
            if (_customers.Values.Any(c => (string?)c["reference"] == reference))
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique.") });
            }

            var id = ++_nextId;
            var customer = new JsonObject
            {
                ["id"] = id,
                ["first_name"] = (string?)input["first_name"],
                ["last_name"] = (string?)input["last_name"],
                ["email"] = (string?)input["email"],
                ["reference"] = reference,
            };
            _customers[id] = customer;
            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
        }

        if (method == HttpMethod.Get && (m = Regex.Match(path, @"^/customers/(\d+)/subscriptions\.json$")).Success)
        {
            var customerId = int.Parse(m.Groups[1].Value);
            var items = _subscriptions.Values.Where(s => (int)s["customer"]!["id"]! == customerId)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() });
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()));
        }

        if (method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var input = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            var product = _products.FirstOrDefault(p => (string?)p["handle"] == (string?)input["product_handle"]);
            var customerId = (int?)input["customer_id"];
            if (product is null || customerId is null || !_customers.ContainsKey(customerId.Value))
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Product or customer invalid") });
            }

            if ((string?)input["payment_collection_method"] is not ("remittance" or "invoice"))
            {
                return Json(HttpStatusCode.UnprocessableEntity,
                    new JsonObject { ["errors"] = new JsonArray($"No payment method was on file for the ${(long)product["price_in_cents"]! / 100m:0.00} balance") });
            }

            var id = ++_nextId;
            var now = DateTimeOffset.UtcNow;
            var subscription = new JsonObject
            {
                ["id"] = id,
                ["state"] = "active",
                ["product"] = product.DeepClone(),
                ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                ["currency"] = "USD",
                ["payment_collection_method"] = (string?)input["payment_collection_method"],
                ["created_at"] = now.ToString("O"),
                ["current_period_ends_at"] = now.AddMonths(1).ToString("O"),
                ["next_assessment_at"] = now.AddMonths(1).ToString("O"),
                ["customer"] = _customers[customerId.Value].DeepClone(),
            };
            _subscriptions[id] = subscription;
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        if ((m = Regex.Match(path, @"^/subscriptions/(\d+)\.json$")).Success)
        {
            var id = int.Parse(m.Groups[1].Value);
            if (!_subscriptions.TryGetValue(id, out var subscription))
            {
                return Text(HttpStatusCode.NotFound, "");
            }

            if (method == HttpMethod.Get)
            {
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() });
            }

            if (method == HttpMethod.Delete)
            {
                if ((string?)subscription["state"] == "canceled")
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled.") });
                }

                subscription["state"] = "canceled";
                subscription["canceled_at"] = DateTimeOffset.UtcNow.ToString("O");
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() });
            }
        }

        if (method == HttpMethod.Post && (m = Regex.Match(path, @"^/subscriptions/(\d+)/migrations\.json$")).Success)
        {
            var id = int.Parse(m.Groups[1].Value);
            if (!_subscriptions.TryGetValue(id, out var subscription))
            {
                return Text(HttpStatusCode.NotFound, "");
            }

            var input = JsonNode.Parse(body!)!["migration"]!.AsObject();
            var product = _products.FirstOrDefault(p => (string?)p["handle"] == (string?)input["product_handle"]);
            if (product is null || (string?)subscription["product"]!["handle"] == (string?)product["handle"])
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Invalid migration") });
            }

            subscription["product"] = product.DeepClone();
            subscription["product_price_in_cents"] = (long)product["price_in_cents"]!;
            return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        return Text(HttpStatusCode.NotFound, "");
    }

    private void AddProduct(string handle, string name, long priceInCents, bool archived = false)
    {
        _products.Add(new JsonObject
        {
            ["id"] = ++_nextId,
            ["handle"] = handle,
            ["name"] = name,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["archived_at"] = archived ? DateTimeOffset.UtcNow.ToString("O") : null,
        });
    }

    private static string? QueryValue(HttpRequestMessage request, string name)
    {
        var query = request.RequestUri!.Query.TrimStart('?');
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pieces = part.Split('=', 2);
            if (Uri.UnescapeDataString(pieces[0]) == name)
            {
                return pieces.Length > 1 ? Uri.UnescapeDataString(pieces[1]) : string.Empty;
            }
        }

        return null;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Text(HttpStatusCode status, string text) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
}
