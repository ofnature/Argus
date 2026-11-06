using System;
using System.Collections.Generic;
using System.Linq;
using Argus.Core.Data;
using Argus.Core.Model;

namespace Argus.Core.Calc;

/// <summary>
/// The unattended trip's decisions that need no game: which returned vessels call for a trip, and how many repair
/// kits to take from the company chest and to put back.
/// </summary>
public static class TripRules
{
    /// <summary>One voyage of one vessel: a voyage the trip has already gone for is not gone for again.</summary>
    public static (VesselType Type, int Slot, uint ReturnTime) Key(Vessel v) => (v.Type, v.Slot, v.ReturnTime);

    /// <summary>Vessels back from a voyage the trip has not gone for yet.</summary>
    public static List<Vessel> Due(IEnumerable<Vessel> vessels, DateTime nowUtc, IReadOnlySet<(VesselType, int, uint)> tried)
        => PanelText.Returned(vessels, nowUtc).Where(v => !tried.Contains(Key(v))).ToList();

    /// <summary>Kits to take: enough to repair every part of every vessel that is back, less those already carried.</summary>
    public static int KitsToTake(int needed, int carried) => Math.Max(0, needed - carried);

    /// <summary>Kits to put back: what was taken and not used. Never the ones the player carried before.</summary>
    public static int KitsToReturn(int carriedBefore, int carriedNow) => Math.Max(0, carriedNow - carriedBefore);
}
