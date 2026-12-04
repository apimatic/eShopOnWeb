using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Requests.ClassApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's local time. Class times arrive from Mindbody with their UTC offset; session grid and availability
/// times are site wall-clock text and need the studio's offset for their own date. The offset is learned from the
/// offsets Mindbody puts on class times (the sandbox refuses the site-list call that would name the zone), kept per
/// date for a few hours so a DST change during a weeks-long run is picked up, and never frozen as a constant.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<DateOnly, (TimeSpan Offset, DateTimeOffset At)> _byDate = new();
    private TimeSpan? _last;

    public SiteClock(MindbodyGateway gateway, TimeProvider time)
    {
        _gateway = gateway;
        _time = time;
    }

    /// <summary>Remember the offsets of class times just read from Mindbody.</summary>
    public void Learn(IEnumerable<DateTimeOffset> classTimes)
    {
        foreach (var t in classTimes)
        {
            _byDate[DateOnly.FromDateTime(t.DateTime)] = (t.Offset, _time.GetUtcNow());
            _last = t.Offset;
        }
    }

    /// <summary>The studio's date now, from the last offset seen (UTC before any is known).</summary>
    public DateOnly Today() => DateOnly.FromDateTime(_time.GetUtcNow().ToOffset(_last ?? TimeSpan.Zero).DateTime);

    /// <summary>The studio's offset for one date.</summary>
    public async Task<TimeSpan> OffsetAsync(DateOnly date, CancellationToken ct) => (await OffsetsAsync(date, date, ct))(date);

    /// <summary>Offsets for every date in [from, to]; a date with no class data takes the nearest known date's offset.</summary>
    public async Task<Func<DateOnly, TimeSpan>> OffsetsAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        bool Fresh(DateOnly d) => _byDate.TryGetValue(d, out var v) && now - v.At < Ttl;
        if (!Fresh(from) || !Fresh(to))
        {
            var end = to < from.AddDays(60) ? to : from.AddDays(60);
            await LearnFromClasses(from.AddDays(-3), end.AddDays(3), ct);
            if (_byDate.IsEmpty) await LearnFromClasses(from.AddDays(-30), from.AddDays(60), ct);
        }

        var known = _byDate.Select(k => (Day: k.Key.DayNumber, k.Value.Offset)).ToList();
        if (known.Count == 0)
            throw new StudioException(502, "The studio's time zone could not be determined.");
        return d => known.OrderBy(k => Math.Abs(k.Day - d.DayNumber)).First().Offset;
    }

    private async Task LearnFromClasses(DateOnly start, DateOnly end, CancellationToken ct)
    {
        var response = await _gateway.Read(c => c.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
            RequestStartDateTime = new DateTimeOffset(start.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
            RequestEndDateTime = new DateTimeOffset(end.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
            RequestLimit = 100,
        }, c.Options, c.Ct), ct);
        Learn((response.Classes ?? []).Where(x => x.StartDateTime.HasValue).Select(x => x.StartDateTime!.Value));
    }
}
