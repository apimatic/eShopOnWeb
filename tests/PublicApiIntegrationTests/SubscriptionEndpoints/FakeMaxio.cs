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

public enum WriteBehaviour
{
    Succeed,
    ActThenDropConnection,
    DropConnection,
    ServerError
}

/// <summary>
/// A stand-in for Maxio at the HTTP level, so that the real SDK runs in the tests.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _nextId = 100;

    public List<(HttpMethod Method, Uri Uri, string Body)> Requests { get; } = new();
    public Dictionary<string, int> Customers { get; } = new();
    public List<(int Id, int CustomerId, string Plan, string Reference, string State)> Subscriptions { get; } = new();

    public WriteBehaviour CustomerCreation { get; set; } = WriteBehaviour.Succeed;
    public WriteBehaviour SubscriptionCreation { get; set; } = WriteBehaviour.Succeed;

    public int PostsTo(string path) =>
        Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith(path));

    public void AddSubscription(int customerId, string plan, string reference, string state = "active") =>
        Subscriptions.Add((_nextId++, customerId, plan, reference, state));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add((request.Method, request.RequestUri!, body));
            return Respond(request.Method, request.RequestUri!, body);
        }
    }

    private HttpResponseMessage Respond(HttpMethod method, Uri uri, string body)
    {
        var path = uri.AbsolutePath;
        var reference = Uri.UnescapeDataString(uri.Query.Replace("?reference=", string.Empty));

        if (method == HttpMethod.Get && path.EndsWith("/products.json"))
        {
            return Json(HttpStatusCode.OK, new JsonArray(
                Product("pro", "Pro Plan", 29900, requiresCard: false),
                Product("basic", "Basic Plan", 2900, requiresCard: false),
                Product("card-only", "Card Plan", 1000, requiresCard: true),
                Product("retired", "Retired Plan", 100, requiresCard: false, archived: true)));
        }

        if (method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
        {
            return Customers.TryGetValue(reference, out var id)
                ? Json(HttpStatusCode.OK, Customer(id, reference))
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (method == HttpMethod.Post && path.EndsWith("/customers.json"))
        {
            var created = JsonNode.Parse(body)!["customer"]!["reference"]!.GetValue<string>();
            return Write(CustomerCreation, () =>
            {
                Customers[created] = _nextId++;
                return Customer(Customers[created], created);
            });
        }

        if (method == HttpMethod.Get && path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[^2]);
            return Json(HttpStatusCode.OK, new JsonArray(Subscriptions
                .Where(s => s.CustomerId == customerId)
                .Select(s => (JsonNode)Subscription(s.Id, s.Plan, s.Reference, s.State))
                .ToArray()));
        }

        if (method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
        {
            var found = Subscriptions.FirstOrDefault(s => s.Reference == reference);
            return found.Id == 0
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json(HttpStatusCode.OK, Subscription(found.Id, found.Plan, found.Reference, found.State));
        }

        if (method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            var sent = JsonNode.Parse(body)!["subscription"]!;
            var plan = sent["product_handle"]!.GetValue<string>();
            if (plan == "card-only")
            {
                return Json(HttpStatusCode.UnprocessableEntity,
                    new JsonObject { ["errors"] = new JsonArray("Payment profile: cannot be blank.") });
            }

            return Write(SubscriptionCreation, () =>
            {
                AddSubscription(sent["customer_id"]!.GetValue<int>(), plan, sent["reference"]!.GetValue<string>());
                var added = Subscriptions[^1];
                return Subscription(added.Id, added.Plan, added.Reference, added.State);
            });
        }

        return new HttpResponseMessage(HttpStatusCode.NotImplemented);
    }

    private static HttpResponseMessage Write(WriteBehaviour behaviour, Func<JsonNode> act)
    {
        switch (behaviour)
        {
            case WriteBehaviour.ActThenDropConnection:
                act();
                throw new HttpRequestException("connection reset");
            case WriteBehaviour.DropConnection:
                throw new HttpRequestException("connection reset");
            case WriteBehaviour.ServerError:
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            default:
                return Json(HttpStatusCode.Created, act());
        }
    }

    private static JsonNode Product(string handle, string name, long cents, bool requiresCard, bool archived = false) =>
        new JsonObject
        {
            ["product"] = new JsonObject
            {
                ["id"] = cents,
                ["handle"] = handle,
                ["name"] = name,
                ["price_in_cents"] = cents,
                ["interval"] = 1,
                ["interval_unit"] = "month",
                ["require_credit_card"] = requiresCard,
                ["archived_at"] = archived ? "2020-01-01T00:00:00Z" : null
            }
        };

    private static JsonNode Customer(int id, string reference) =>
        new JsonObject { ["customer"] = new JsonObject { ["id"] = id, ["reference"] = reference } };

    private static JsonObject Subscription(int id, string plan, string reference, string state) =>
        new()
        {
            ["subscription"] = new JsonObject
            {
                ["id"] = id,
                ["reference"] = reference,
                ["state"] = state,
                ["currency"] = "USD",
                ["product_price_in_cents"] = 29900,
                ["next_assessment_at"] = "2030-02-01T00:00:00Z",
                ["product"] = new JsonObject { ["handle"] = plan, ["name"] = plan }
            }
        };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
}
