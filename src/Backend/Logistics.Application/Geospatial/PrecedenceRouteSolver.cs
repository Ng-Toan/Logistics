using System.Diagnostics;

namespace Logistics.Application.Geospatial;

// Open directed path: index zero stays fixed, all pickups precede deliveries.
public sealed class PrecedenceRouteSolver
{
    // Matrix node 0 is context only, not a pickup. Service identities never enter the solver.
    // Reuse the directed precedence algorithm with the origin included in its initial mask.
    public int[] SolveFromOrigin(RouteCostMatrix matrix, int servicePickupCount, TimeSpan budget, CancellationToken token)
    {
        if (servicePickupCount < 1 || servicePickupCount >= matrix.Durations.Length - 1)
            throw new ArgumentOutOfRangeException(nameof(servicePickupCount));
        return Solve(matrix, servicePickupCount + 1, budget, token);
    }
    public const double Epsilon = 0.000001;
    public static bool Better(double seconds, double meters, double baseSeconds, double baseMeters) =>
        double.IsFinite(seconds) && double.IsFinite(meters) &&
        (seconds < baseSeconds - Epsilon || Math.Abs(seconds - baseSeconds) <= Epsilon && meters < baseMeters - Epsilon);

    public int[] Solve(RouteCostMatrix matrix, int pickupCount, TimeSpan budget, CancellationToken token)
    {
        var n = matrix.Durations.Length; matrix.Validate(n);
        if (n < 2 || pickupCount < 1 || pickupCount >= n) throw new ArgumentOutOfRangeException(nameof(pickupCount));
        var clock = Stopwatch.StartNew(); token.ThrowIfCancellationRequested();
        return n <= 12 ? Exact() : Improve();

        (double seconds, double meters) Edge(int a, int b) => matrix.Durations[a][b] is double s && matrix.Distances[a][b] is double m ? (s, m) : (double.PositiveInfinity, double.PositiveInfinity);
        (double seconds, double meters) Cost(int[] order)
        {
            double s = 0, m = 0;
            for (var i = 1; i < n; i++) { var edge = Edge(order[i - 1], order[i]); s += edge.seconds; m += edge.meters; }
            return (s, m);
        }
        int[] Baseline() => Enumerable.Range(0, n).ToArray();
        int[] Exact()
        {
            var states = 1 << n; var pickupMask = (1 << pickupCount) - 1;
            var seconds = Enumerable.Repeat(double.PositiveInfinity, states * n).ToArray();
            var meters = Enumerable.Repeat(double.PositiveInfinity, states * n).ToArray();
            var previous = Enumerable.Repeat(-1, states * n).ToArray();
            seconds[n] = meters[n] = 0;
            for (var mask = 1; mask < states; mask += 2)
            {
                token.ThrowIfCancellationRequested();
                if (clock.Elapsed >= budget) throw new GeoProviderException(GeoFailure.Timeout);
                for (var last = 0; last < n; last++)
                {
                    var at = mask * n + last; if (!double.IsFinite(seconds[at])) continue;
                    for (var next = 1; next < n; next++)
                    {
                        if ((mask & (1 << next)) != 0 || next >= pickupCount && (mask & pickupMask) != pickupMask) continue;
                        var edge = Edge(last, next); var s = seconds[at] + edge.seconds; var m = meters[at] + edge.meters;
                        var to = (mask | (1 << next)) * n + next;
                        if (!Better(s, m, seconds[to], meters[to])) continue;
                        seconds[to] = s; meters[to] = m; previous[to] = last;
                    }
                }
            }
            var finalMask = states - 1; var end = -1; double bestS = double.PositiveInfinity, bestM = double.PositiveInfinity;
            for (var i = pickupCount; i < n; i++)
                if (Better(seconds[finalMask * n + i], meters[finalMask * n + i], bestS, bestM))
                { end = i; bestS = seconds[finalMask * n + i]; bestM = meters[finalMask * n + i]; }
            var baseline = Baseline(); var baseCost = Cost(baseline);
            if (end < 0 || !Better(bestS, bestM, baseCost.seconds, baseCost.meters)) return baseline;
            var order = new int[n]; var remaining = finalMask;
            for (var i = n - 1; i >= 0; i--)
            {
                order[i] = end; var prev = previous[remaining * n + end]; remaining ^= 1 << end; end = prev;
            }
            return order;
        }
        int[] Improve()
        {
            var best = Baseline(); var bestCost = Cost(best);
            // Deterministic first improvement swaps/relocations within either group.
            // Full directed path cost includes the pickup→delivery connector.
            while (clock.Elapsed < budget)
            {
                var changed = false;
                for (var i = 1; i < n && !changed; i++) for (var j = 1; j < n && !changed; j++)
                {
                    token.ThrowIfCancellationRequested(); if (clock.Elapsed >= budget) return best;
                    if (i == j || (i < pickupCount) != (j < pickupCount)) continue;
                    for (var mode = 0; mode < 2; mode++)
                    {
                        var candidate = (int[])best.Clone();
                        if (mode == 0) (candidate[i], candidate[j]) = (candidate[j], candidate[i]);
                        else { var list = candidate.ToList(); var item = list[i]; list.RemoveAt(i); list.Insert(j, item); candidate = list.ToArray(); }
                        var cost = Cost(candidate);
                        if (!Better(cost.seconds, cost.meters, bestCost.seconds, bestCost.meters)) continue;
                        best = candidate; bestCost = cost; changed = true; break;
                    }
                }
                if (!changed) break;
            }
            token.ThrowIfCancellationRequested(); return best;
        }
    }
}
