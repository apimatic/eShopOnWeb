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

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>What the fake does with the next POST /subscriptions.json.</summary>
public enum CreateSubscriptionBehavior
{
    Succeed,
    Reject422,
    /// <summary>Maxio applies the write, then the connection drops before the response arrives.</summary>
    ApplyThenDropConnection,
    /// <summary>The connection drops and Maxio never saw the write.</summary>
    DropConnectionWithoutApplying,
}

/// <summary>
/// A stateful stand-in for the Maxio API, plugged in as the primary handler of the SDK's named HttpClient.
/// Records every request (with its body, read while it is still readable) so tests can count writes.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string FamilyHandle = "test-family"; // matches appsettings.test.json

    private readonly object _gate = new();
    private readonly Dictionary<string, JsonObject> _customersByReference = new();
    private readonly Dictionary<string, JsonObject> _subscriptionsByReference = new();
    private int _nextId = 1000;

    public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = new();

    public List<JsonObject> Products { get; } = new()
    {
        Product(1, "eshop-pro", "Pro Plan", 29900),
        Product(2, "basic-plan", "Basic Plan", 2900),
    };

    public bool RelationshipInvoicing { get; set; } = true;

    /// <summary>Behaviours for successive subscription creates; when empty, creates succeed.</summary>
    public Queue<CreateSubscriptionBehavior> CreateSubscriptionBehaviors { get; } = new();

    public TimeSpan CreateSubscriptionDelay { get; set; } = TimeSpan.Zero;

    /// <summary>When true, the next customer create is applied and then its connection drops.</summary>
    public bool DropConnectionAfterNextCustomerCreate { get; set; }

    /// <summary>The next N subscription reads (lookup by reference, or a customer's list) answer 400.</summary>
    public int FailNextSubscriptionReads { get; set; }

    private bool ConsumeReadFailure()
    {
        lock (_gate)
        {
            if (FailNextSubscriptionReads <= 0)
            {
                return false;
            }
            FailNextSubscriptionReads--;
            return true;
        }
    }

    public int Count(HttpMethod method, string pathSuffix)
    {
        lock (_gate)
        {
            return Requests.Count(r => r.Method == method && r.Uri.AbsolutePath.EndsWith(pathSuffix, StringComparison.Ordinal));
        }
    }

    public IReadOnlyList<JsonObject> SentBodies(HttpMethod method, string pathSuffix)
    {
        lock (_gate)
        {
            return Requests.Where(r => r.Method == method && r.Uri.AbsolutePath.EndsWith(pathSuffix, StringComparison.Ordinal) && r.Body is not null)
                .Select(r => JsonNode.Parse(r.Body!)!.AsObject())
                .ToList();
        }
    }

    public int SubscriptionCount { get { lock (_gate) { return _subscriptionsByReference.Count; } } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add((request.Method, request.RequestUri!, body));
        }

        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);

        if (request.Method == HttpMethod.Get && path == $"/product_families/handle:{FamilyHandle}/products.json")
        {
            var page = int.Parse(query["page"] ?? "1");
            var perPage = int.Parse(query["per_page"] ?? "20");
            var items = Products.Skip((page - 1) * perPage).Take(perPage).Select(p => new JsonObject { ["product"] = p.DeepClone() });
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray<JsonNode?>()));
        }

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["relationship_invoicing_enabled"] = RelationshipInvoicing } });
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            lock (_gate)
            {
                return _customersByReference.TryGetValue(query["reference"] ?? "", out var customer)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            var c = JsonNode.Parse(body!)!["customer"]!.AsObject();
            var reference = (string)c["reference"]!;
            lock (_gate)
            {
                if (_customersByReference.ContainsKey(reference))
                {
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
                }
                var customer = new JsonObject { ["id"] = ++_nextId, ["reference"] = reference, ["email"] = (string?)c["email"] };
                _customersByReference[reference] = customer;
                if (DropConnectionAfterNextCustomerCreate)
                {
                    DropConnectionAfterNextCustomerCreate = false;
                    throw new HttpRequestException("connection reset by peer");
                }
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            if (CreateSubscriptionDelay > TimeSpan.Zero)
            {
                await Task.Delay(CreateSubscriptionDelay, cancellationToken);
            }
            CreateSubscriptionBehavior behavior;
            lock (_gate)
            {
                behavior = CreateSubscriptionBehaviors.Count > 0 ? CreateSubscriptionBehaviors.Dequeue() : CreateSubscriptionBehavior.Succeed;
            }
            switch (behavior)
            {
                case CreateSubscriptionBehavior.Reject422:
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("No payment method was on file for the $299.00 balance") });
                case CreateSubscriptionBehavior.DropConnectionWithoutApplying:
                    throw new HttpRequestException("connection reset by peer");
            }

            var s = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            var subscription = Subscription(++_nextId, (string)s["reference"]!, (string)s["product_handle"]!);
            lock (_gate)
            {
                _subscriptionsByReference[(string)s["reference"]!] = subscription;
            }
            if (behavior == CreateSubscriptionBehavior.ApplyThenDropConnection)
            {
                throw new HttpRequestException("connection reset by peer");
            }
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        var isSubscriptionRead = request.Method == HttpMethod.Get &&
            (path == "/subscriptions/lookup.json" || (path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal)));
        if (isSubscriptionRead && ConsumeReadFailure())
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("simulated failure") };
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            lock (_gate)
            {
                return _subscriptionsByReference.TryGetValue(query["reference"] ?? "", out var subscription)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            lock (_gate)
            {
                var items = _subscriptionsByReference.Values.Select(v => new JsonObject { ["subscription"] = v.DeepClone() });
                return Json(HttpStatusCode.OK, new JsonArray(items.ToArray<JsonNode?>()));
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent($"FakeMaxio: no route for {request.Method} {path}") };
    }

    /// <summary>Marks a stored subscription as canceled (as if canceled in Maxio).</summary>
    public void Cancel(string reference)
    {
        lock (_gate)
        {
            _subscriptionsByReference[reference]["state"] = "canceled";
        }
    }

    public static JsonObject Product(int id, string handle, string name, long priceInCents, bool archived = false)
    {
        var product = new JsonObject
        {
            ["id"] = id,
            ["handle"] = handle,
            ["name"] = name,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["product_family"] = new JsonObject { ["handle"] = FamilyHandle },
        };
        if (archived)
        {
            product["archived_at"] = "2026-01-01T00:00:00-05:00";
        }
        return product;
    }

    private JsonObject Subscription(int id, string reference, string productHandle)
    {
        var product = Products.First(p => (string)p["handle"]! == productHandle);
        return new JsonObject
        {
            ["id"] = id,
            ["state"] = "active",
            ["reference"] = reference,
            ["product_price_in_cents"] = product["price_in_cents"]!.GetValue<long>(),
            ["currency"] = "USD",
            ["created_at"] = "2026-12-12T10:00:00-05:00",
            ["current_period_ends_at"] = "2027-01-12T10:00:00-05:00",
            ["next_assessment_at"] = "2027-01-12T10:00:00-05:00",
            ["product"] = product.DeepClone(),
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
