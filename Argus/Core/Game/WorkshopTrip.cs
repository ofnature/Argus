using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Argus.Core.Calc;
using Argus.Core.Data;
using Argus.Core.Model;
using Argus.Core.Store;
using Argus.Windows;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons.Automation;
using ECommons.GameHelpers;
using ECommons;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using Lumina.Excel.Sheets;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Argus.Core.Game;

/// <summary>
/// The unattended trip (asked for 2026-11-05: vessels come back while the user is at work and sit idle). When a vessel
/// of this character's FC is back and this is the character named in Settings, it asks the user's other automation
/// plugins to stop after their current run (<see cref="SuitePlugins"/>), waits until they and the character are free,
/// gives 15 seconds' notice in chat, then: Lifestream to the FC workshop, Magitek Repair Materials out of the
/// workshop's company chest (Charon), the Voyage Control Panel and a collect-and-resend run
/// (<see cref="VoyageRunner"/>), the kits it took and did not use back into the chest, and it waits there for the
/// next one.
///
/// <para>The workshop has its own company chest a few yalms from the panel (seen in the Empyreum workshop
/// 2026-11-05, Daedalus recording), so the kits never leave the workshop. A voyage the trip has gone for once is not
/// gone for again (<see cref="TripRules.Due"/>), so a trip that fails or is stopped does not repeat until another
/// vessel comes back. Anything unexpected ends the trip and leaves the character where it is.</para>
/// </summary>
internal sealed unsafe class WorkshopTrip
{
    public enum Phase
    {
        Idle,

        /// <summary>Asked the other plugins to stop after their run; waiting for them and for the character.</summary>
        Clearing,

        /// <summary>The 15 seconds' notice in chat before the character is moved.</summary>
        Countdown,

        Travelling,
        TakingKits,
        AtPanel,
        Collecting,
        ReturningKits,
    }

    private enum ChestStep
    {
        Open,
        Asked,
        Closing,
    }

    /// <summary>EObjName rows: the panel (AutoRetainer's <c>Lang.PanelName</c>) and the workshop's company chest.</summary>
    private const uint PanelNameRow = 2005274;
    private const uint ChestNameRow = 2000470;

    private const string ChestAddon = "FreeCompanyChest";
    private const string MenuAddon = "SelectString";

    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan IdleCheckEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AskAgainEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Notice = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TravelTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LifestreamStartGrace = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TravelSettle = TimeSpan.FromSeconds(10);

    /// <summary>How long the panel has to sit on one screen before the trip takes it as left there, not in use.</summary>
    private static readonly TimeSpan PanelUntouched = TimeSpan.FromSeconds(30);

    private const string Busy = "busy";
    private static readonly TimeSpan ReachTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ChestTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClickGap = TimeSpan.FromSeconds(2);

    /// <summary>Close enough to use an object; the player walks to within <see cref="WalkWithin"/>.</summary>
    private const float InteractRange = 3.5f;
    private const float WalkWithin = 2f;
    private const int MaxInteracts = 4;

    private readonly Plugin plugin;
    private readonly LifestreamIpc lifestream;
    private readonly SuitePlugins suite;
    private readonly CharonChest chest;
    private readonly HashSet<(VesselType, int, uint)> tried = new();

    private DateTime lastStep = DateTime.MinValue;
    private DateTime lastIdleCheck = DateTime.MinValue;
    private DateTime lastAsk;
    private DateTime phaseSince;
    private DateTime stepSince;
    private DateTime lastWalk = DateTime.MinValue;
    private DateTime lastClick = DateTime.MinValue;
    private int interacts;
    private bool sawLifestreamBusy;
    private DateTime travelQuietSince;
    private string? panelSignature;
    private DateTime panelSince;
    private ChestStep chestStep;
    private int kitsBefore;
    private int kitsTaken;
    private string? panelResult;

    public WorkshopTrip(Plugin plugin)
    {
        this.plugin = plugin;
        lifestream = new LifestreamIpc(Service.PluginInterface);
        suite = new SuitePlugins(Service.PluginInterface);
        chest = new CharonChest(Service.PluginInterface);
    }

    public Phase Current { get; private set; } = Phase.Idle;

    public bool Active => Current != Phase.Idle;

    /// <summary>What the trip is doing or waiting for, for Settings.</summary>
    public string Status { get; private set; } = string.Empty;

    /// <summary>How the last trip ended, and when.</summary>
    public string LastOutcome { get; private set; } = string.Empty;

    public DateTime LastOutcomeUtc { get; private set; } = DateTime.MinValue;

    /// <summary>This client is logged in as the character Settings names for the trip.</summary>
    public bool IsTripCharacter
        => PrefsSyncMessage.SameName(plugin.Config.UnattendedCharacter, Service.ObjectTable.LocalPlayer?.Name.TextValue);

    public void Update(DateTime nowUtc)
    {
        if (nowUtc - lastStep < Interval)
            return;
        lastStep = nowUtc;

        try
        {
            Step(nowUtc);
        }
        catch (Exception ex)
        {
            Service.Log.Error(ex, "Argus: unattended trip step failed");
            Fail("something went wrong; see the log");
        }
    }

    /// <summary>Stopped by the player (<c>/argus stop</c>): also stops the run and Lifestream's walking.</summary>
    public void Cancel()
    {
        if (!Active)
            return;
        if (Current is Phase.Travelling or Phase.TakingKits or Phase.AtPanel or Phase.ReturningKits)
            lifestream.Abort();
        plugin.Runner.Cancel();
        End("Stopped by you.", false);
    }

    private void Step(DateTime now)
    {
        if (Active && !Service.ClientState.IsLoggedIn)
        {
            Fail("logged out");
            return;
        }

        switch (Current)
        {
            case Phase.Idle:
                CheckDue(now);
                break;
            case Phase.Clearing:
                Clearing(now);
                break;
            case Phase.Countdown:
                Countdown(now);
                break;
            case Phase.Travelling:
                Travelling(now);
                break;
            case Phase.TakingKits:
                if (MoveKits(now, take: true) == true)
                    Begin(Phase.AtPanel, now);
                break;
            case Phase.AtPanel:
                AtPanel(now);
                break;
            case Phase.Collecting:
                Collecting(now);
                break;
            case Phase.ReturningKits:
                if (MoveKits(now, take: false) == true)
                    End(panelResult ?? "Done.", true);
                break;
        }
    }

    private void CheckDue(DateTime now)
    {
        if (!IsTripCharacter || Service.ObjectTable.LocalPlayer == null)
        {
            Status = string.Empty;
            return;
        }

        if (now - lastIdleCheck < IdleCheckEvery)
            return;
        lastIdleCheck = now;

        var fc = OwnFreeCompany();
        if (fc == null)
        {
            Status = "Waiting: Argus has not seen this character's workshop yet.";
            return;
        }

        var due = TripRules.Due(fc.Vessels, now, tried);
        if (due.Count == 0)
        {
            var next = fc.Vessels.Where(v => v.IsOut(now)).OrderBy(v => v.ReturnTime).FirstOrDefault();
            Status = next == null ? "Waiting: no vessel is out." : $"Waiting: {next.Name} is back in {Formatting.Duration(next.Remaining(now))}.";
            return;
        }

        foreach (var v in PanelText.Returned(fc.Vessels, now))
            tried.Add(TripRules.Key(v));

        var names = string.Join(", ", due.Select(v => v.Name));
        Service.Log.Information("Argus: unattended trip for {Names}", names);
        Chat($"{names} {(due.Count == 1 ? "is" : "are")} back. Asking your other plugins to stop after their current run, then going to the workshop.");
        suite.RequestStopAfterRun();
        lastAsk = now;
        Begin(Phase.Clearing, now);
    }

    private void Clearing(DateTime now)
    {
        if (now - lastAsk > AskAgainEvery)
        {
            suite.RequestStopAfterRun();
            lastAsk = now;
        }

        if (Waiting(now) is { } wait)
        {
            Status = wait;
            return;
        }

        Chat($"Going to the workshop in {Notice.TotalSeconds:0} seconds to collect and resend. /argus stop to cancel.");
        Begin(Phase.Countdown, now);
    }

    private void Countdown(DateTime now)
    {
        if (Waiting(now) is not null)
        {
            Begin(Phase.Clearing, now);
            return;
        }

        var left = Notice - (now - phaseSince);
        if (left > TimeSpan.Zero)
        {
            Status = $"Going to the workshop in {Math.Ceiling(left.TotalSeconds):0} s (/argus stop to cancel).";
            return;
        }

        if (WorkshopReader.IsWorkshopLoaded())
        {
            BeginKits(now);
            return;
        }

        if (lifestream.WorkshopBlocker(Service.PlayerState.ContentId) is { } blocker)
        {
            Fail(blocker);
            return;
        }

        if (!lifestream.GoToWorkshop())
        {
            Fail("Lifestream would not start (is it loaded and idle?)");
            return;
        }

        sawLifestreamBusy = false;
        travelQuietSince = now;
        Begin(Phase.Travelling, now);
        Status = "Travelling to the workshop (Lifestream)…";
    }

    private void Travelling(DateTime now)
    {
        var busy = lifestream.IsBusy();
        if (busy == true)
            sawLifestreamBusy = true;

        var free = NotFree() == null;
        if (busy != true && free && WorkshopReader.IsWorkshopLoaded())
        {
            BeginKits(now);
            return;
        }

        // Lifestream is done the moment it picks "Move to the company workshop", a moment before the loading screen
        // starts (seen 2026-11-07: 0.2 s idle and free in the house), so it has stopped only once it stays that way.
        if (busy == true || !free)
            travelQuietSince = now;

        var waited = now - phaseSince;
        if (waited > TravelTimeout)
        {
            lifestream.Abort();
            Fail("did not reach the workshop in 5 minutes");
        }
        else if (now - travelQuietSince > TravelSettle && (sawLifestreamBusy || waited > LifestreamStartGrace))
        {
            Fail(sawLifestreamBusy ? "Lifestream stopped before the workshop" : "Lifestream did not start");
        }
    }

    private void BeginKits(DateTime now)
    {
        kitsBefore = PartsInterop.Carried(Supplies.MagitekRepairMaterialsItem);
        // Already at the panel (left there part-way): the chest is out of reach without leaving it; the run repairs
        // with what is carried and skips a vessel it cannot.
        var atPanel = plugin.Runner.PanelSignature() != null;
        kitsTaken = atPanel ? 0 : TripRules.KitsToTake(KitsNeeded(now), kitsBefore);
        panelResult = null;
        if (kitsTaken == 0)
        {
            Begin(Phase.AtPanel, now);
            return;
        }

        chestStep = ChestStep.Open;
        Begin(Phase.TakingKits, now);
    }

    /// <summary>Kits to repair every part of every vessel that is back: the most the run can use.</summary>
    private int KitsNeeded(DateTime now)
    {
        var fc = OwnFreeCompany();
        if (fc == null)
            return 0;

        var kits = 0;
        foreach (var v in PanelText.Returned(fc.Vessels, now))
        {
            try
            {
                kits += Build.From(plugin.Data, v).RepairMaterials;
            }
            catch (KeyNotFoundException)
            {
            }
        }

        return kits;
    }

    /// <summary>
    /// Open the company chest, have Charon take or put back the kits, close it. True when done; a failure ends the
    /// trip (false); null while under way.
    /// </summary>
    private bool? MoveKits(DateTime now, bool take)
    {
        var quantity = take ? kitsTaken : TripRules.KitsToReturn(kitsBefore, PartsInterop.Carried(Supplies.MagitekRepairMaterialsItem));
        var window = PartsInterop.Addon(ChestAddon);
        switch (chestStep)
        {
            case ChestStep.Open:
                Status = take ? $"Taking {quantity} repair kits from the company chest…" : $"Putting {quantity} repair kits back…";
                if (window == null)
                {
                    if (Reach(now, FindByName(ChestNameRow), "company chest") == false)
                        return false;
                    return null;
                }

                if (!(take ? chest.Take(Supplies.MagitekRepairMaterialsItem, quantity) : chest.Put(Supplies.MagitekRepairMaterialsItem, quantity)))
                {
                    Fail(chest.LastError ?? "Charon refused");
                    return false;
                }

                chestStep = ChestStep.Asked;
                stepSince = now;
                return null;

            case ChestStep.Asked:
                if (now - stepSince < TimeSpan.FromSeconds(1) || chest.Busy())
                {
                    if (now - stepSince > ChestTimeout)
                    {
                        Fail("Charon did not finish with the chest in a minute");
                        return false;
                    }

                    return null;
                }

                Service.Log.Information("Argus: Charon finished with the chest: {Status}; carrying {Kits} kits",
                    chest.Status(), PartsInterop.Carried(Supplies.MagitekRepairMaterialsItem));
                chestStep = ChestStep.Closing;
                stepSince = now;
                return null;

            default:
                if (window == null)
                    return true;
                if (now - lastClick > ClickGap)
                {
                    Callback.Fire(window, true, -1, Callback.ZeroAtkValue);
                    lastClick = now;
                }

                if (now - stepSince > TimeSpan.FromSeconds(10))
                {
                    Fail("the company chest did not close");
                    return false;
                }

                return null;
        }
    }

    private void AtPanel(DateTime now)
    {
        Status = "Opening the Voyage Control Panel…";
        if (plugin.Runner.Running)
        {
            Begin(Phase.Collecting, now);
            return;
        }

        // The first menu once the trip opens the panel; any other panel screen is one a run left part-way.
        if (plugin.Runner.PanelSignature() != null)
        {
            if (plugin.Runner.Start(now))
            {
                Begin(Phase.Collecting, now);
                return;
            }

            CloseMenu();
            Finish(now, plugin.Runner.LastError ?? "collect and resend would not start");
            return;
        }

        Reach(now, FindByName(PanelNameRow), "Voyage Control Panel");
    }

    private void Collecting(DateTime now)
    {
        if (plugin.Runner.Running)
        {
            Status = $"Collect and resend: {plugin.Runner.Status}";
            stepSince = now;
            return;
        }

        // Let the run's last menu close before walking off.
        if (PartsInterop.Addon(MenuAddon) != null && now - stepSince < TimeSpan.FromSeconds(10))
            return;

        var sent = plugin.Runner.Targets.Count(t => t.State == VoyageRunner.TargetState.Sent);
        Finish(now, plugin.Runner.LastError is { } error
            ? $"Collect and resend stopped: {error} ({sent} of {plugin.Runner.Targets.Count} sent)"
            : $"{sent} of {plugin.Runner.Targets.Count} sent.");
    }

    /// <summary>The panel part is over: put back what was taken and not used, then end.</summary>
    private void Finish(DateTime now, string result)
    {
        panelResult = result;
        if (kitsTaken > 0 && TripRules.KitsToReturn(kitsBefore, PartsInterop.Carried(Supplies.MagitekRepairMaterialsItem)) > 0)
        {
            chestStep = ChestStep.Open;
            Begin(Phase.ReturningKits, now);
            return;
        }

        End(result, true);
    }

    /// <summary>
    /// Walk to an object and use it. Null while under way (the caller watches for the window it opens), false when it
    /// is not there or does not open.
    /// </summary>
    private bool? Reach(DateTime now, IGameObject? obj, string what)
    {
        if (now - stepSince > ReachTimeout)
        {
            Fail($"could not open the {what}");
            return false;
        }

        if (obj == null)
            return null;

        var player = Service.ObjectTable.LocalPlayer;
        if (player == null)
            return null;

        var walking = lifestream.IsBusy() == true;
        if (Flat(player.Position, obj.Position) > InteractRange)
        {
            if (!walking && now - lastWalk > ClickGap)
            {
                lifestream.WalkTo(obj.Position, WalkWithin);
                lastWalk = now;
            }

            return null;
        }

        if (walking || now - lastClick < ClickGap || !Player.Interactable || Player.IsAnimationLocked)
            return null;
        if (interacts >= MaxInteracts)
        {
            Fail($"the {what} did not open");
            return false;
        }

        Service.TargetManager.Target = obj;
        TargetSystem.Instance()->InteractWithObject((GameObjectStruct*)obj.Address, false);
        lastClick = now;
        interacts++;
        return null;
    }

    private static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));

    /// <summary>The nearest targetable event object carrying this EObjName row's name.</summary>
    private static IGameObject? FindByName(uint nameRow)
    {
        var name = Service.DataManager.GetExcelSheet<EObjName>().GetRowOrDefault(nameRow)?.Singular.ExtractText();
        var player = Service.ObjectTable.LocalPlayer;
        if (string.IsNullOrEmpty(name) || player == null)
            return null;

        return Service.ObjectTable
            .Where(o => o.ObjectKind == ObjectKind.EventObj && o.IsTargetable && o.Name.TextValue.Equals(name, StringComparison.OrdinalIgnoreCase))
            .OrderBy(o => Vector3.Distance(o.Position, player.Position))
            .FirstOrDefault();
    }

    /// <summary>Leave the panel's first menu when the run would not start.</summary>
    private static void CloseMenu()
    {
        var addon = PartsInterop.Addon(MenuAddon);
        if (addon == null)
            return;
        var menu = new AddonMaster.SelectString(addon);
        var index = PanelText.Find(menu.Entries.Select(e => e.Text).ToList(), PanelText.CancelPanel);
        if (index >= 0)
            menu.Entries[index].Select();
    }

    /// <summary>This character's FC record: the one its client reports, else the one it last read.</summary>
    private FreeCompanyRecord? OwnFreeCompany()
    {
        var id = WorkshopReader.CurrentFreeCompanyId();
        if (id != 0 && plugin.Fleet.Store.TryGet(id, out var fc))
            return fc;

        var contentId = Service.PlayerState.ContentId;
        return plugin.Fleet.Store.Companies.Where(c => c.ContentId == contentId).OrderByDescending(c => c.LastSeenUtc).FirstOrDefault();
    }

    /// <summary>What still has to finish before the character can be moved, or null when nothing.</summary>
    private string? Waiting(DateTime now)
    {
        var leftAtPanel = LeftAtPanel(now);
        var busy = suite.Busy();
        if (lifestream.IsBusy() == true)
            busy.Add("Lifestream");
        if (plugin.Runner.Running || plugin.RepairInterop.Running || plugin.PartsInterop.Running || plugin.PlannerInterop.Applying)
            busy.Add("Argus");
        if (busy.Count > 0)
            return $"Waiting for {string.Join(", ", busy)} to finish.";
        if (NotFree() is not { } why)
            return null;
        // At the panel the character is busy in its event. One nobody has touched for a while was left by a run that
        // stopped part-way (or Argus reloading mid-run), and the trip carries on from it rather than wait for ever.
        if (why == Busy && leftAtPanel)
            return null;
        return why == Busy && panelSignature != null
            ? $"Waiting: at the Voyage Control Panel (taken as left there after {PanelUntouched.TotalSeconds:0} s untouched)."
            : $"Waiting: {why}.";
    }

    /// <summary>The character is at the panel, on a screen a run can start from, and it has not changed for a while.</summary>
    private bool LeftAtPanel(DateTime now)
    {
        var signature = plugin.Runner.PanelSignature();
        if (signature != panelSignature)
        {
            panelSignature = signature;
            panelSince = now;
        }

        return signature != null && now - panelSince >= PanelUntouched;
    }

    /// <summary>Why the character cannot be moved right now, or null when it can.</summary>
    private static string? NotFree()
    {
        if (Service.ObjectTable.LocalPlayer == null)
            return "not logged in";

        var c = Service.Condition;
        if (c[ConditionFlag.BoundByDuty] || c[ConditionFlag.BoundByDuty56] || c[ConditionFlag.BoundByDuty95])
            return "in a duty";
        if (c[ConditionFlag.InCombat])
            return "in combat";
        if (c[ConditionFlag.InDutyQueue] || c[ConditionFlag.WaitingForDuty] || c[ConditionFlag.WaitingForDutyFinder])
            return "queued for a duty";
        if (c[ConditionFlag.BetweenAreas] || c[ConditionFlag.BetweenAreas51] || !GenericHelpers.IsScreenReady())
            return "loading";
        if (c[ConditionFlag.OccupiedInCutSceneEvent] || c[ConditionFlag.WatchingCutscene] || c[ConditionFlag.WatchingCutscene78])
            return "in a cutscene";
        if (c[ConditionFlag.Crafting] || c[ConditionFlag.PreparingToCraft] || c[ConditionFlag.ExecutingCraftingAction])
            return "crafting";
        if (c[ConditionFlag.Gathering] || c[ConditionFlag.ExecutingGatheringAction] || c[ConditionFlag.Fishing])
            return "gathering";
        if (c[ConditionFlag.Casting] || c[ConditionFlag.Occupied] || c[ConditionFlag.OccupiedInEvent] || c[ConditionFlag.OccupiedInQuestEvent]
            || c[ConditionFlag.OccupiedSummoningBell] || c[ConditionFlag.TradeOpen])
            return Busy;
        return null;
    }

    private void Begin(Phase phase, DateTime now)
    {
        Current = phase;
        phaseSince = now;
        stepSince = now;
        interacts = 0;
    }

    private void Fail(string reason) => End($"Stopped: {reason}.", false);

    private void End(string outcome, bool ok)
    {
        if (!ok)
            Service.Log.Warning("Argus: unattended trip {Outcome}", outcome);
        else
            Service.Log.Information("Argus: unattended trip done: {Outcome}", outcome);

        Chat(ok ? $"Unattended resend finished: {outcome} Waiting here for the next one." : $"Unattended resend {char.ToLowerInvariant(outcome[0])}{outcome[1..]}");
        Current = Phase.Idle;
        Status = string.Empty;
        LastOutcome = outcome;
        LastOutcomeUtc = DateTime.UtcNow;
    }

    private static void Chat(string message) => Service.ChatGui.Print(message, "Argus");
}
