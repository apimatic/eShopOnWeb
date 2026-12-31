using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

public enum Fault
{
    None,

    /// <summary>The write takes effect, then the connection drops before the reply.</summary>
    DropAfterApplying,

    /// <summary>The connection drops and nothing happens.</summary>
    DropWithoutApplying,

    Respond503,

    Respond422
}

/// <summary>
/// An in-memory stand-in for the parts of the Maxio API the integration calls, plugged in underneath
/// the real SDK.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public const string FamilyHandle = "test-family";

    private readonly object _gate = new();

    public List<(HttpMethod Method, Uri Uri)> Requests { get; } = new();
    public Dictionary<string, int> Customers { get; } = new();
    public List<FakeSubscription> Subscriptions { get; } = new();

    public Fault OnCreateCustomer { get; set; }
    public Fault OnCreateSubscription { get; set; }

    /// <summary>When set, a subscription create signals <see cref="CreateStarted"/> and waits for this.</summary>
    public TaskCompletionSource? HoldCreate { get; set; }
    public TaskCompletionSource CreateStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int CustomerCreates => Count(HttpMethod.Post, "/customers.json");
    public int SubscriptionCreates => Count(HttpMethod.Post, "/subscriptions.json");

    private int Count(HttpMethod method, string path)
    {
        lock (_gate)
        {
            return Requests.Count(r => r.Method == method && r.Uri.AbsolutePath.EndsWith(path, StringComparison.Ordinal));
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add((request.Method, uri));
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json") && HoldCreate is not null)
        {
            CreateStarted.TrySetResult();
            await HoldCreate.Task.WaitAsync(cancellationToken);
        }

        lock (_gate)
        {
            return Route(request.Method, path, uri.Query, body);
        }
    }

    private HttpResponseMessage Route(HttpMethod method, string path, string query, string? body)
    {
        if (method == HttpMethod.Get && path.EndsWith($"/product_families/handle:{FamilyHandle}/products.json"))
        {
            return Json(new[]
            {
                new { product = Product("test-pro", "Test Pro", 29900) },
                new { product = Product("test-basic", "Test Basic", 2900) },
                new { product = Product("test-retired", "Retired", 100, archived: true) }
            });
        }

        if (method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
        {
            var reference = QueryValue(query, "reference");
            return Customers.TryGetValue(reference, out var id)
                ? Json(new { customer = new { id, reference } })
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (method == HttpMethod.Post && path.EndsWith("/customers.json"))
        {
            var customer = JsonDocument.Parse(body!).RootElement.GetProperty("customer");
            var reference = customer.GetProperty("reference").GetString()!;
            return Write(OnCreateCustomer, "Reference: must be unique.", () =>
            {
                var id = 100 + Customers.Count;
                Customers.Add(reference, id);
                return new { customer = new { id, reference } };
            });
        }

        if (method == HttpMethod.Get && path.Contains("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[^2]);
            return Json(Subscriptions.Where(s => s.CustomerId == customerId)
                .Select(s => new { subscription = Body(s) }));
        }

        if (method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
        {
            var reference = QueryValue(query, "reference");
            var found = Subscriptions.FirstOrDefault(s => s.Reference == reference);
            return found is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json(new { subscription = Body(found) });
        }

        if (method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            var requested = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
            // As on the real site: with no payment method, only invoice billing is accepted.
            if (!requested.TryGetProperty("payment_collection_method", out var collection)
                || collection.GetString() != "remittance")
            {
                return Json(new { errors = new[] { "No payment method was on file." } },
                    HttpStatusCode.UnprocessableEntity);
            }

            return Write(OnCreateSubscription, "A payment method is required.", () =>
            {
                var created = new FakeSubscription
                {
                    Id = 500 + Subscriptions.Count,
                    CustomerId = requested.GetProperty("customer_id").GetInt32(),
                    PlanHandle = requested.GetProperty("product_handle").GetString()!,
                    Reference = requested.GetProperty("reference").GetString()!
                };
                Subscriptions.Add(created);
                return new { subscription = Body(created) };
            });
        }

        throw new InvalidOperationException($"Unexpected Maxio call: {method} {path}");
    }

    private static HttpResponseMessage Write(Fault fault, string rejection, Func<object> apply)
    {
        switch (fault)
        {
            case Fault.DropWithoutApplying:
                throw new HttpRequestException("connection reset");
            case Fault.DropAfterApplying:
                apply();
                throw new HttpRequestException("connection reset");
            case Fault.Respond503:
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            case Fault.Respond422:
                return Json(new { errors = new[] { rejection } }, HttpStatusCode.UnprocessableEntity);
            default:
                return Json(apply(), HttpStatusCode.Created);
        }
    }

    private static object Product(string handle, string name, long price, bool archived = false) => new
    {
        handle,
        name,
        price_in_cents = price,
        interval = 1,
        interval_unit = "month",
        archived_at = archived ? "2026-01-01T00:00:00Z" : null,
        product_family = new { handle = FamilyHandle }
    };

    private static object Body(FakeSubscription subscription)
    {
        var price = subscription.PlanHandle == "test-pro" ? 29900 : 2900;
        return new
        {
            id = subscription.Id,
            state = subscription.State,
            reference = subscription.Reference,
            currency = "USD",
            product_price_in_cents = price,
            next_assessment_at = "2030-02-01T00:00:00Z",
            created_at = "2030-01-01T00:00:00Z",
            product = Product(subscription.PlanHandle, subscription.PlanHandle, price)
        };
    }

    private static string QueryValue(string query, string key) =>
        query.TrimStart('?').Split('&')
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair[0] == key)
            .Select(pair => Uri.UnescapeDataString(pair[1]))
            .Single();

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
}

public class FakeSubscription
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public string State { get; set; } = "active";
}
