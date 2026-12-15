#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace SekhemaHelper;

public sealed class SekhemaRoom
{
    public int Layer, Index;
    public readonly List<int> NextConnections = new();
    public bool IsChosen;
    public IntPtr Address, WidgetAddr;
    public bool HasWidget;
    public Vector2 ScreenPos, ScreenSize;
    public string? RoomType, Reward, Affliction;
    public Vector2 ScreenCenter => ScreenPos + ScreenSize * 0.5f;
}

public sealed class SekhemaFloor
{
    public readonly List<List<SekhemaRoom>> Layers = new();
    public int PlayerLayer = -1, PlayerRoom = -1;
    public bool IsValid;
    public IntPtr MapElement, FloorObj, FloorDataAddr;
    public int WidgetCount;
    public string Status = "";

    public SekhemaRoom? Get(int layer, int room) =>
        layer >= 0 && layer < Layers.Count && room >= 0 && room < Layers[layer].Count ? Layers[layer][room] : null;

    // Widget bounds are deliberately not part of the decision; they are live.
    internal bool SameGraph(SekhemaFloor? other)
    {
        if (other == null || FloorDataAddr != other.FloorDataAddr || PlayerLayer != other.PlayerLayer ||
            PlayerRoom != other.PlayerRoom || Layers.Count != other.Layers.Count) return false;
        for (int l = 0; l < Layers.Count; l++)
        {
            var a = Layers[l];
            var b = other.Layers[l];
            if (a.Count != b.Count) return false;
            for (int r = 0; r < a.Count; r++)
                if (a[r].Address != b[r].Address || a[r].IsChosen != b[r].IsChosen ||
                    !CollectionsMarshal.AsSpan(a[r].NextConnections).SequenceEqual(CollectionsMarshal.AsSpan(b[r].NextConnections))) return false;
        }
        return true;
    }
}
