#nullable enable
using System.Collections.Generic;

namespace SekhemaHelper;

internal sealed class RoomPlan
{
    private readonly record struct Inputs(SekhemaFloor Floor, ProfileContent? Profile, string ProfileName,
        bool Debug, bool Draw, bool SuppressMerchant, int WaterThreshold, bool SuppressHonour, int HonourThreshold,
        int Water, double Honour, int Evasion, int Shield, int Armour, int Life, bool Queen);
    private Inputs inputs;
    private readonly Dictionary<(int, int), double> weights = new();
    private readonly Dictionary<(int, int), WeightCalculator.Contribution> contributions = new();
    private PathFinder.Ranking ranking;
    private int hits, evaluations, lowWater, highHonour;
    private double roomScore, curseScore, rewardScore;
    internal readonly Dictionary<(int, int), string> Labels = new();
    internal List<(int layer, int room)> Path { get; private set; } = new();

    internal void Invalidate() => inputs = default;

    internal void Update(SekhemaFloor classified, SekhemaHelperSettings s, WeightCalculator calc)
    {
        s.Profiles.TryGetValue(s.CurrentProfile, out var profile);
        var next = new Inputs(classified, profile, s.CurrentProfile, s.DebugEnable, s.DrawBestPath,
            s.SuppressMerchantLowWater, s.MerchantWaterThreshold, s.SuppressHonourRestoreHighPct, s.HonourRestoreThresholdPct,
            calc.Water, calc.HonourPct, calc.Evasion, calc.EnergyShield, calc.Armour, calc.Life, calc.HasQueenOfTheForest);
        if (next == inputs) { hits++; return; }
        evaluations++;
        weights.Clear();
        contributions.Clear();
        Labels.Clear();
        lowWater = highHonour = 0;
        foreach (var layer in classified.Layers)
        foreach (var room in layer)
        {
            var key = (room.Layer, room.Index);
            var (weight, debug) = calc.Calculate(room, s.DebugEnable, out var breakdown);
            weights[key] = weight;
            contributions[key] = breakdown;
            if (breakdown.Suppression == "low-water") lowWater++;
            if (breakdown.Suppression == "high-honour") highHonour++;
            if (s.DebugEnable) Labels[key] = $"W:{weight:F0}\n{debug}";
        }
        ranking = default;
        roomScore = curseScore = rewardScore = 0;
        if (s.DrawBestPath)
        {
            Path = PathFinder.FindBestPath(classified, weights, out ranking);
            foreach (var key in Path)
            {
                var detail = contributions[key];
                roomScore += detail.Room;
                curseScore += detail.Affliction;
                rewardScore += detail.Reward;
            }
        }
        else Path.Clear();
        inputs = next;
    }

    public object GetDiagnostics() => new
    {
        hits, evaluations, rooms = weights.Count, steps = Path.Count, ranking.Total, ranking.Alternative,
        ranking.Connectivity, ranking.RewardTie, roomScore, curseScore, rewardScore, lowWater, highHonour,
    };
}
