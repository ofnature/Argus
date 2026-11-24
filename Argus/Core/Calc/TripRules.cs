using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Argus.Core.Data;
using Argus.Core.Model;

namespace Argus.Core.Calc;

/// <summary>
/// The unattended trip's decisions that need no game: which returned vessels call for a trip, how many repair kits
/// and ceruleum tanks to take from the company chest and to put back, and how many tanks to buy from the workshop's
/// mammet.
/// </summary>
public static class TripRules
{
    /// <summary>One voyage of one vessel: a voyage the trip has already gone for is not gone for again.</summary>
    public static (VesselType Type, int Slot, uint ReturnTime) Key(Vessel v) => (v.Type, v.Slot, v.ReturnTime);

    /// <summary>Vessels back from a voyage the trip has not gone for yet.</summary>
    public static List<Vessel> Due(IEnumerable<Vessel> vessels, DateTime nowUtc, IReadOnlySet<(VesselType, int, uint)> tried)
        => PanelText.Returned(vessels, nowUtc).Where(v => !tried.Contains(Key(v))).ToList();

    /// <summary>
    /// What to take from the chest to carry <paramref name="wanted"/>, less what is carried already: kits enough to
    /// repair every part of every vessel that is back, tanks up to the stock the player keeps.
    /// </summary>
    public static int ToTake(int wanted, int carried) => Math.Max(0, wanted - carried);

    /// <summary>What to put back: what was taken (or bought) and not used. Never the ones the player carried before.</summary>
    public static int ToPutBack(int carriedBefore, int carriedNow) => Math.Max(0, carriedNow - carriedBefore);

    /// <summary>
    /// Tanks to buy so that the player carries <paramref name="stock"/> once the chest had none left to give, without
    /// spending the Free Company's credits below <paramref name="reserve"/>.
    /// </summary>
    public static int TanksToBuy(int stock, int carried, long credits, long reserve, int price)
    {
        var missing = Math.Max(0, stock - carried);
        if (missing == 0 || price <= 0)
            return 0;
        var affordable = Math.Max(0, (credits - reserve) / price);
        return (int)Math.Min(missing, affordable);
    }

    private static readonly Regex Number = new(@"\d[\d,.]*\d|\d", RegexOptions.Compiled);

    /// <summary>
    /// The mammet's purchase confirmation, for that many credits ("Purchase the tank of ceruleum for 100 company
    /// credits?", recorded 2026-11-24). Only a prompt naming ceruleum and the exact cost is answered.
    /// </summary>
    public static bool IsTankPurchasePrompt(string prompt, long cost)
    {
        if (prompt.IndexOf("ceruleum", StringComparison.OrdinalIgnoreCase) < 0
            || prompt.IndexOf("company credits", StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        foreach (Match m in Number.Matches(prompt))
        {
            var digits = new string(m.Value.Where(char.IsDigit).ToArray());
            if (long.TryParse(digits, out var n) && n == cost)
                return true;
        }

        return false;
    }
}
