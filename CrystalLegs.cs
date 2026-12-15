#nullable enable
namespace SekhemaHelper;

using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using GameHelper.Navigation;

// Grid buffers are replaced rather than mutated by AreaInstance. Door sets are
// snapshots: compare their contents and keep the old set when unchanged.
internal sealed class CrystalTerrain(byte[]? grid, int stride, HashSet<(int, int)>? doors, bool enabled)
{
    public bool Matches(byte[]? data, int bytesPerRow, HashSet<(int, int)>? overrides, bool walkable) =>
        enabled == walkable && grid == data && stride == bytesPerRow &&
        (doors == overrides || (doors != null && overrides != null && doors.SetEquals(overrides)));

    public bool CanWalk => enabled && grid != null && stride > 0 && grid.Length >= stride;
    public HashSet<(int, int)>? Doors => doors;

    public CrystalLegs.Leg Search(Vector2 a, Vector2 b, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var span = Vector2.Distance(a, b);
        string reason;
        if (!enabled) reason = "disabled";
        else if (!CanWalk) reason = "no-grid";
        else if (span > WalkablePathfinder.DefaultMaxDistance) reason = "distance-limit";
        else
        {
            var result = WalkablePathfinder.Search(grid!, stride, a, b, doors, cancellationToken: token);
            if (result.Path is { Count: >= 2 }) return new(result.Path, result.SmoothedLength, "A*");
            reason = result.Path == null ? result.Status.ToString() : "same-cell";
        }
        return new([a, b], span, reason);
    }
}

// Built off-thread; published instances are never mutated. Carry forward only
// pairs actually requested by this tour, never a history of player positions.
internal sealed class CrystalLegs
{
    internal readonly record struct Leg(List<Vector2> Path, float Length, string Reason);
    private readonly Dictionary<(Vector2, Vector2), Leg> legs = new();
    private readonly CrystalTerrain terrain;
    private CrystalLegs? previous;
    private readonly CancellationToken token;
    public int Reused { get; private set; }
    public int Computed { get; private set; }

    public CrystalLegs(CrystalTerrain terrain, CrystalLegs? previous, CancellationToken token)
    {
        this.terrain = terrain;
        this.previous = previous?.terrain == terrain ? previous : null;
        this.token = token;
    }

    public void Complete() => previous = null;
    public float Dist(Vector2 a, Vector2 b) => Get(a, b).Length;

    private Leg Get(Vector2 a, Vector2 b)
    {
        var key = a.X < b.X || (a.X == b.X && a.Y <= b.Y) ? (a, b) : (b, a);
        if (legs.TryGetValue(key, out var leg)) return leg;
        if (previous != null && previous.legs.TryGetValue(key, out leg)) Reused++;
        else
        {
            leg = terrain.Search(a, b, token);
            Computed++;
        }
        legs.Add(key, leg);
        return leg;
    }

    public Leg Oriented(Vector2 a, Vector2 b)
    {
        var leg = Get(a, b);
        var points = leg.Path;
        if (Vector2.DistanceSquared(points[0], a) <= Vector2.DistanceSquared(points[^1], a)) return leg;
        var reverse = new List<Vector2>(points);
        reverse.Reverse();
        return leg with { Path = reverse };
    }
}
