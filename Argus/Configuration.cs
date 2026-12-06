using System;
using System.Collections.Generic;
using Argus.Core.Calc;
using Argus.Core.Model;
using Argus.Windows.Dock;
using Dalamud.Configuration;

namespace Argus;

/// <summary>Planner preferences, kept separately per vessel type because subs and airships level at different paces.</summary>
[Serializable]
public sealed class PlannerPrefs
{
    public RouteGoal Goal = RouteGoal.ExpPerHour;

    /// <summary>Maximum voyage length in hours, 0 = no cap. A cap of 24/36/48 fits a daily re-dispatch cycle.</summary>
    public int DurationCapHours = 0;

    /// <summary>Add the next progression sector (unlocks a sector, map or vessel slot) to must-include automatically.</summary>
    public bool ProgressionAutoInclude = true;

    /// <summary>Plan with sectors the FC has not unlocked yet (useful for what-if planning).</summary>
    public bool IgnoreUnlocks = false;

    /// <summary>Use the average EXP bonus (surveillance/favor rolls) instead of the guaranteed one when ranking routes.</summary>
    public bool AverageBonus = false;

    /// <summary>
    /// Plan for discovering the next sector instead of EXP: shortest voyage through the progression sector (discovery
    /// is a roll on every survey there) and builds ranked by surveillance tier, favor line and speed. Off by default.
    /// </summary>
    public bool UnlockFocus = false;

    /// <summary>Item the planner is farming for; 0 plans for EXP. Mutually exclusive with <see cref="UnlockFocus"/>.</summary>
    public uint FarmItem;

    /// <summary>
    /// Farm for gil: rank submarine routes by expected vendor value of everything they bring back. Mutually exclusive
    /// with <see cref="FarmItem"/> and <see cref="UnlockFocus"/>; ignored for airships, which have no drop rates.
    /// </summary>
    public bool FarmGil;

    /// <summary>
    /// Loot tier the Builder's gil builds must reach at every sector they visit: 3 = the richest pool (Extravagant
    /// salvage on map 1), 2 = tier 2 or better, 1 = any. Per vessel like the rest.
    /// </summary>
    public int GilTier = 3;

    /// <summary>
    /// Submarines: the map this vessel was last planned on (the Planner page, or the map opened in game); 0 lets the
    /// planner pick from its current route. Offered again beside the game's map list.
    /// </summary>
    public uint Map;

    public PlannerPrefs Clone() => (PlannerPrefs)MemberwiseClone();
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    // Server info bar
    public bool ShowDtrBar = true;
    public bool DtrShowSubmarines = true;
    public bool DtrShowAirships = true;

    // Planner overlay docked to the in-game voyage window
    public bool ShowPlannerOverlay = true;

    /// <summary>Share the fleet with other game clients over Daedalus's LAN relay, both ways. Off until asked for.</summary>
    public bool ShareFleetOverLan;

    /// <summary>
    /// The character whose planner settings every PC follows, set the same on every PC (like Charon's fleet leader).
    /// The PC logged in as this character sends each vessel's settings over the LAN; every other PC with sharing on
    /// takes them in place of its own. Empty: settings stay on each PC.
    /// </summary>
    public string SettingsMaster = string.Empty;

    /// <summary>
    /// Pin an "Argus" tab to a screen edge, like Daedalus, Charon and Ariadne: pointing at it pops the fleet out
    /// beside it. Off until asked for; the ordinary window still opens with /argus.
    /// </summary>
    public bool EdgeDockEnabled;

    /// <summary>Which screen edge the tab sits on. Dragging the tab changes it.</summary>
    public DockEdge EdgeDockEdge = DockEdge.Left;

    /// <summary>Where along that edge the tab's centre sits, 0 = top or left end, 1 = the far end. Dragging changes it.</summary>
    public float EdgeDockAlong = 0.5f;

    /// <summary>
    /// Tick on the overlay: after Apply has selected every sector, press Deploy and confirm. Off by default, and it
    /// only ever fires from the player pressing Apply.
    /// </summary>
    public bool DeployAfterApply;

    /// <summary>
    /// Start collect and resend by itself when the Voyage Control Panel opens with a vessel back, once per opening.
    /// Off by default: the button beside the panel does the same on a click.
    /// </summary>
    public bool AutoRunAtPanel;

    /// <summary>
    /// The character that goes to the workshop on its own when a vessel comes back (the unattended trip,
    /// <c>WorkshopTrip</c>); empty = no one. A name rather than a switch, so two clients sharing this config never both go.
    /// </summary>
    public string UnattendedCharacter = string.Empty;

    /// <summary>
    /// Ceruleum tanks the trip keeps in the bags (user's choices 2026-11-24 and 2026-12-06): before the voyages and again
    /// after sending, it takes what is missing from the company chest and buys what the chest is short of from the
    /// workshop's mammet. 0 = the trip leaves tanks alone.
    /// </summary>
    public int TankStock;

    /// <summary>Company credits the trip never spends below when it buys tanks.</summary>
    public int CreditReserve;

    // Main window
    public bool OpenOnWorkshopEnter = false;

    /// <summary>FCs the user hid from the overview/DTR, by FC id.</summary>
    public HashSet<ulong> HiddenFreeCompanies = new();

    /// <summary>
    /// The settings every vessel of a type shared before they were stored per vessel. Now only the starting point for a
    /// vessel the planner has not been used with yet, so upgrading changes nothing until a vessel is edited.
    /// </summary>
    public PlannerPrefs SubmarinePlanner = new();
    public PlannerPrefs AirshipPlanner = new();

    /// <summary>
    /// Planner settings per vessel, so a progression, a farming and a levelling submarine each keep their own route
    /// type. Keyed by FC, type and slot: the slot is stable for a vessel's life and, unlike the name, survives a rename.
    /// </summary>
    public Dictionary<string, PlannerPrefs> VesselPlanners = new();

    public static string VesselKey(Vessel vessel) => $"{vessel.FreeCompanyId}:{vessel.Type}:{vessel.Slot}";

    public PlannerPrefs PlannerFor(Vessel vessel)
    {
        var key = VesselKey(vessel);
        if (!VesselPlanners.TryGetValue(key, out var prefs))
        {
            prefs = (vessel.Type == VesselType.Airship ? AirshipPlanner : SubmarinePlanner).Clone();
            VesselPlanners[key] = prefs;
        }

        return prefs;
    }

    public void Save() => Service.PluginInterface.SavePluginConfig(this);
}
