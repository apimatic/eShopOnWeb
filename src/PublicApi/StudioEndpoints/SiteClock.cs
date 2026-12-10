using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Short-lived cache for studio reference data. Failures are never cached.</summary>
public sealed class ReferenceCache
{
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, object Value)> _items = new();
    private readonly TimeSpan _ttl;

    public ReferenceCache(TimeProvider clock, TimeSpan? ttl = null)
    {
        _clock = clock;
        _ttl = ttl ?? TimeSpan.FromMinutes(10);
    }

    public async Task<T> GetAsync<T>(string key, Func<Task<T>> load) where T : class
    {
        var now = _clock.GetUtcNow();
        if (_items.TryGetValue(key, out var hit) && now - hit.At < _ttl) return (T)hit.Value;
        var value = await load();
        _items[key] = (now, value);
        return value;
    }
}

/// <summary>The studio's time zone: every time handed out carries the offset valid at that instant.</summary>
public sealed class SiteClock
{
    public const string Format = "yyyy-MM-dd'T'HH:mm:sszzz";

    public TimeZoneInfo Zone { get; }
    private readonly TimeProvider _clock;

    public SiteClock(TimeZoneInfo zone, TimeProvider clock)
    {
        Zone = zone;
        _clock = clock;
    }

    public DateTimeOffset Now => _clock.GetUtcNow();

    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), Zone).DateTime);

    /// <summary>Mindbody class/appointment times are the studio's wall clock; the offset parsed from them is not meaningful.</summary>
    public DateTimeOffset FromSiteLocal(DateTimeOffset wire) => FromSiteLocal(wire.DateTime);

    /// <summary>Appointment times from Mindbody are UTC date-times without an offset.</summary>
    public static DateTimeOffset FromUtcWire(DateTimeOffset wire) => new(DateTime.SpecifyKind(wire.DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);

    public DateTimeOffset FromSiteLocal(DateTime wallClock)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (Zone.IsInvalidTime(unspecified)) unspecified = unspecified.AddHours(1);   // spring-forward gap
        var offset = Zone.GetUtcOffset(unspecified);
        if (Zone.IsAmbiguousTime(unspecified)) offset = Zone.GetAmbiguousTimeOffsets(unspecified)[^1];   // first occurrence (DST)
        return new DateTimeOffset(unspecified, offset);
    }

    public DateTime ToSiteWallClock(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, Zone).DateTime;

    public string Out(DateTimeOffset instant)
    {
        var local = TimeZoneInfo.ConvertTime(instant, Zone);
        return local.ToString(Format, System.Globalization.CultureInfo.InvariantCulture);
    }

    public DateTimeOffset DayStart(DateOnly day) => FromSiteLocal(day.ToDateTime(TimeOnly.MinValue));
}

/// <summary>
/// Mindbody drops a cancelled class visit from the client's schedule and visit list, so "already cancelled" cannot be
/// read back from it. This remembers (in this process only) the cancellations this app carried out, so a repeated
/// DELETE gets the same success. Losing it on restart only turns a late repeat into a 404.
/// </summary>
public sealed class CancelledBookings
{
    private static readonly TimeSpan Keep = TimeSpan.FromDays(30);
    private const int MaxEntries = 50_000;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _done = new();

    public CancelledBookings(TimeProvider clock) => _clock = clock;

    public bool Has(string key) => _done.TryGetValue(key, out var at) && _clock.GetUtcNow() - at < Keep;

    public void Add(string key)
    {
        var now = _clock.GetUtcNow();
        _done[key] = now;
        if (_done.Count > MaxEntries)
            foreach (var kv in _done)
                if (now - kv.Value >= Keep) _done.TryRemove(kv.Key, out _);
    }
}
