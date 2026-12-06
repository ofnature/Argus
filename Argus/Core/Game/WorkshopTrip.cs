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
/// gives 15 seconds' notice in chat, then: Lifestream to the FC workshop, Magitek Repair Materials and ceruleum tanks
/// out of the workshop's company chest (Charon), tanks the chest is short of bought from the workshop's mammet, the
/// Voyage Control Panel and a collect-and-resend run (<see cref="VoyageRunner"/>), the kits it took and did not use
/// back into the chest, the tanks the voyages burned replaced (chest, then mammet), and it waits there for the next one.
///
/// <para>The workshop has its own company chest a few yalms from the panel (seen in the Empyreum workshop
/// 2026-11-05, Daedalus recording), so the kits never leave the workshop. Tanks are a minimum the player keeps in the
/// bags (<see cref="Configuration.TankStock"/>), topped up before the run and again after it (user's choice
/// 2026-12-06: topping up only before left the bags short by what the voyages burned), with company credits down to
/// <see cref="Configuration.CreditReserve"/>; a purchase that cannot be made is noted and the trip goes ahead with the
/// tanks carried. A voyage the trip has gone for once is not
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
        TakingSupplies,
        BuyingTanks,
        AtPanel,
        Collecting,
        ReturningSupplies,
    }

    private enum ChestStep
    {
        Open,
        Asked,
        Closing,
    }

    private enum BuyStep
    {
        /// <summary>Walking to the mammet, then its menu's "Company Credit Exchange".</summary>
        Find,

        /// <summary>The credit shop is open: ask for the next lot.</summary>
        Shop,

        /// <summary>Waiting for the game's "Purchase ... for N company credits?".</summary>
        Confirm,

        /// <summary>Answered Yes: waiting for the tanks in the bags.</summary>
        Delivered,

        Close,
    }

    /// <summary>EObjName rows: the panel (AutoRetainer's <c>Lang.PanelName</c>) and the workshop's company chest.</summary>
    private const uint PanelNameRow = 2005274;
    private const uint ChestNameRow = 2000470;

    /// <summary>
    /// ENpcBase row of "Mammet Voyager #004A", the workshop's company credit shop (FccShop 2752515: Ceruleum Tank, 100
    /// credits, FC rank 6). Talking to it opens a <c>SelectIconString</c>, then <c>FreeCompanyCreditShop</c>; a purchase
    /// is callback <c>0, row, quantity</c> and a <c>SelectYesno</c>; the shop closes with <c>-1</c> (Daedalus recording
    /// 2026-11-24).
    /// </summary>
    private const uint MammetNpc = 1011274;

    private const string ChestAddon = "FreeCompanyChest";
    private const string MenuAddon = "SelectString";
    private const string MammetMenuAddon = "SelectIconString";
    private const string ShopAddon = "FreeCompanyCreditShop";
    private const string ConfirmAddon = "SelectYesno";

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
    private bool travelRetried;
    private ChestStep chestStep;
    private readonly Queue<(uint Item, int Quantity, bool Take)> moves = new();
    private int kitsBefore;
    private int kitsTaken;
    private int tanksAsked;
    private bool chestCheckedForTanks;
    private BuyStep buyStep;
    private int buyQuantity;
    private long buyCost;
    private int buyExpect;
    private int tanksBought;
    private long tanksCost;
    private string? buyStopped;
    private readonly List<string> notes = new();
    private string? reachError;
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
        if (Current is Phase.Travelling or Phase.TakingSupplies or Phase.BuyingTanks or Phase.AtPanel or Phase.ReturningSupplies)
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
            case Phase.TakingSupplies:
            case Phase.ReturningSupplies:
                if (MoveSupplies(now) == true)
                    AfterChest(now);
                break;
            case Phase.BuyingTanks:
                BuyingTanks(now);
                break;
            case Phase.AtPanel:
                AtPanel(now);
                break;
            case Phase.Collecting:
                Collecting(now);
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
            BeginSupplies(now);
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

        travelRetried = false;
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
            BeginSupplies(now);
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
            TravelFailed(now, "did not reach the workshop in 5 minutes");
        }
        else if (now - travelQuietSince > TravelSettle && (sawLifestreamBusy || waited > LifestreamStartGrace))
        {
            TravelFailed(now, sawLifestreamBusy ? "Lifestream stopped before the workshop" : "Lifestream did not start");
        }
    }

    /// <summary>
    /// Lifestream gives up on a step after 30 s: the house's entry prompt never came (2026-11-22), the teleport did
    /// not start right after a duty (2026-11-23). A second go from wherever it stopped is asked for once.
    /// </summary>
    private void TravelFailed(DateTime now, string reason)
    {
        if (!travelRetried && lifestream.GoToWorkshop())
        {
            travelRetried = true;
            Service.Log.Information("Argus: unattended trip: {Reason}; asking Lifestream once more", reason);
            Chat($"{reason}; trying once more.");
            sawLifestreamBusy = false;
            travelQuietSince = now;
            Begin(Phase.Travelling, now);
            Status = "Travelling to the workshop (Lifestream, second try)…";
            return;
        }

        Fail(reason);
    }

    private void BeginSupplies(DateTime now)
    {
        kitsBefore = PartsInterop.Carried(Supplies.MagitekRepairMaterialsItem);
        var tanksBefore = PartsInterop.Carried(Supplies.CeruleumTankItem);
        // Already at the panel (left there part-way): the chest and the mammet are out of reach without leaving it;
        // the run repairs and fuels with what is carried and skips a vessel it cannot.
        var atPanel = plugin.Runner.PanelSignature() != null;
        kitsTaken = atPanel ? 0 : TripRules.ToTake(KitsNeeded(now), kitsBefore);
        tanksAsked = atPanel ? 0 : TripRules.ToTake(plugin.Config.TankStock, tanksBefore);
        chestCheckedForTanks = false;
        panelResult = null;

        moves.Clear();
        if (kitsTaken > 0)
            moves.Enqueue((Supplies.MagitekRepairMaterialsItem, kitsTaken, true));
        if (tanksAsked > 0)
            moves.Enqueue((Supplies.CeruleumTankItem, tanksAsked, true));
        if (moves.Count == 0)
        {
            Begin(Phase.AtPanel, now);
            return;
        }

        chestStep = ChestStep.Open;
        Begin(Phase.TakingSupplies, now);
    }

    /// <summary>Out of the chest: to the mammet when the chest had too few tanks for the stock, else <see cref="Next"/>.</summary>
    private void AfterChest(DateTime now)
    {
        if (tanksAsked > 0 && PartsInterop.Carried(Supplies.CeruleumTankItem) < plugin.Config.TankStock)
        {
            if (chestCheckedForTanks)
            {
                buyStep = BuyStep.Find;
                tanksBought = 0;
                tanksCost = 0;
                buyStopped = null;
                Begin(Phase.BuyingTanks, now);
                return;
            }

            // Charon could not look (not loaded, turned off, bags full): buying now could buy what the chest holds.
            notes.Add("No tanks bought: the company chest could not be checked for them.");
        }

        Next(now);
    }

    /// <summary>Supplies done: before the run the panel is next; after it (<see cref="Finish"/> ran) the trip is over.</summary>
    private void Next(DateTime now)
    {
        if (panelResult != null)
            End(panelResult, true);
        else
            Begin(Phase.AtPanel, now);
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

    private static string Things(uint item) => item == Supplies.CeruleumTankItem ? "ceruleum tanks" : "repair kits";

    /// <summary>
    /// Open the company chest, have Charon take or put back each of <see cref="moves"/> in turn, close it. True when
    /// done; a failure ends the trip (false); null while under way.
    /// </summary>
    private bool? MoveSupplies(DateTime now)
    {
        var window = PartsInterop.Addon(ChestAddon);
        switch (chestStep)
        {
            case ChestStep.Open:
            {
                if (moves.Count == 0)
                {
                    chestStep = ChestStep.Closing;
                    stepSince = now;
                    return null;
                }

                var (item, quantity, take) = moves.Peek();
                Status = take ? $"Taking {quantity} {Things(item)} from the company chest…" : $"Putting {quantity} {Things(item)} back…";
                if (window == null)
                {
                    if (Reach(now, FindByName(ChestNameRow), "company chest") == false)
                    {
                        Fail(reachError ?? "could not open the company chest");
                        return false;
                    }

                    return null;
                }

                if (!(take ? chest.Take(item, quantity) : chest.Put(item, quantity)))
                {
                    // Tanks the chest does not have are no reason to stop: the mammet sells them. Charon says so in its
                    // status ("Withdraw: Ceruleum Tank is not in the chest (looked at tab(s) ...)").
                    if (take && item == Supplies.CeruleumTankItem)
                    {
                        chestCheckedForTanks = chest.Status().Contains("not in the chest", StringComparison.OrdinalIgnoreCase);
                        moves.Dequeue();
                        return null;
                    }

                    Fail(chest.LastError ?? "Charon refused");
                    return false;
                }

                chestStep = ChestStep.Asked;
                stepSince = now;
                return null;
            }

            case ChestStep.Asked:
            {
                if (now - stepSince < TimeSpan.FromSeconds(1) || chest.Busy())
                {
                    if (now - stepSince > ChestTimeout)
                    {
                        Fail("Charon did not finish with the chest in a minute");
                        return false;
                    }

                    return null;
                }

                var (item, _, take) = moves.Dequeue();
                var status = chest.Status();
                Service.Log.Information("Argus: Charon finished with the chest: {Status}; carrying {Count} {Things}",
                    status, PartsInterop.Carried(item), Things(item));
                // Whatever it found, the chest has given the tanks it had, unless the bags had no room for them.
                if (take && item == Supplies.CeruleumTankItem)
                    chestCheckedForTanks = !status.Contains("no room", StringComparison.OrdinalIgnoreCase);
                chestStep = ChestStep.Open;
                stepSince = now;
                return null;
            }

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

    /// <summary>
    /// Buy what the chest was short of from the mammet, within the credit reserve, then close its shop. Only a window
    /// that will not close or a question it does not recognise ends the trip: a purchase that cannot be made is noted
    /// and the run goes ahead with the tanks carried.
    /// </summary>
    private void BuyingTanks(DateTime now)
    {
        var shop = PartsInterop.Addon(ShopAddon);
        var menu = PartsInterop.Addon(MammetMenuAddon);
        var carried = PartsInterop.Carried(Supplies.CeruleumTankItem);
        var stock = plugin.Config.TankStock;
        switch (buyStep)
        {
            case BuyStep.Find:
            {
                Status = $"Buying ceruleum tanks from the mammet ({carried} of {stock} carried)…";
                if (shop != null)
                {
                    buyStep = BuyStep.Shop;
                    stepSince = now;
                    return;
                }

                if (menu != null)
                {
                    if (now - lastClick < ClickGap)
                        return;
                    var entries = new AddonMaster.SelectIconString(menu).Entries;
                    var index = PanelText.Find(entries.Select(e => e.Text).ToList(), PanelText.MammetShop);
                    if (index < 0)
                    {
                        StopBuying(now, "the mammet's menu has no Company Credit Exchange");
                        return;
                    }

                    entries[index].Select();
                    lastClick = now;
                    return;
                }

                if (Reach(now, FindMammet(), "mammet's shop") == false)
                    StopBuying(now, reachError ?? "could not reach the mammet");
                return;
            }

            case BuyStep.Shop:
            {
                if (shop == null)
                {
                    StopBuying(now, "the mammet's shop closed");
                    return;
                }

                if (now - lastClick < ClickGap)
                    return;

                var master = new AddonMaster.FreeCompanyCreditShop(shop);
                var row = Array.FindIndex(master.Items, i => i.ItemId == Supplies.CeruleumTankItem);
                if (row < 0)
                {
                    StopBuying(now, "the mammet sells no tanks to this Free Company (it needs rank 6)");
                    return;
                }

                var item = master.Items[row];
                var quantity = Math.Min(
                    TripRules.TanksToBuy(stock, carried, master.CompanyCredits, plugin.Config.CreditReserve, (int)item.Price),
                    item.MaxPurchaseSize);
                if (quantity <= 0)
                {
                    if (carried < stock)
                        StopBuying(now, $"more would spend company credits below the reserve of {plugin.Config.CreditReserve:N0}");
                    else
                        buyStep = BuyStep.Close;
                    stepSince = now;
                    return;
                }

                buyQuantity = quantity;
                buyCost = (long)quantity * item.Price;
                buyExpect = carried + quantity;
                // As the game sends it: 0, the row, the quantity (Daedalus recording 2026-11-24: [i0, u0, u1]).
                Callback.Fire(shop, true, 0, (uint)item.Index, (uint)quantity);
                lastClick = now;
                buyStep = BuyStep.Confirm;
                stepSince = now;
                return;
            }

            case BuyStep.Confirm:
            {
                var addon = PartsInterop.Addon(ConfirmAddon);
                if (addon == null)
                {
                    if (now - stepSince > TimeSpan.FromSeconds(6))
                        StopBuying(now, "the game did not ask to confirm the purchase");
                    return;
                }

                if (now - lastClick < ClickGap)
                    return;

                var prompt = new AddonMaster.SelectYesno(addon) { RespectDisabledButtons = true };
                var text = prompt.Text;
                if (!TripRules.IsTankPurchasePrompt(text, buyCost))
                {
                    Fail($"stopped at a question that is not the purchase of {buyQuantity} tanks for {buyCost:N0} credits; it is left for you: \"{text.Trim()}\"");
                    return;
                }

                var yes = prompt.Addon->YesButton;
                if (yes == null || !yes->IsEnabled)
                {
                    prompt.No();
                    lastClick = now;
                    StopBuying(now, "the game would not allow the purchase");
                    return;
                }

                Service.Log.Information("Argus: buying {Quantity} ceruleum tanks for {Cost} company credits", buyQuantity, buyCost);
                prompt.Yes();
                lastClick = now;
                buyStep = BuyStep.Delivered;
                stepSince = now;
                return;
            }

            case BuyStep.Delivered:
                if (carried >= buyExpect)
                {
                    tanksBought += buyQuantity;
                    tanksCost += buyCost;
                    // A lot is at most 99: ask again until the stock is carried.
                    buyStep = carried >= stock ? BuyStep.Close : BuyStep.Shop;
                    stepSince = now;
                    return;
                }

                if (now - stepSince > TimeSpan.FromSeconds(10))
                    StopBuying(now, "the tanks did not arrive (are the bags full?)");
                return;

            default:
            {
                if (shop != null || menu != null)
                {
                    if (now - stepSince > TimeSpan.FromSeconds(10))
                    {
                        Fail("the mammet's shop did not close");
                        return;
                    }

                    if (now - lastClick < ClickGap)
                        return;
                    lastClick = now;
                    if (shop != null)
                    {
                        Callback.Fire(shop, true, -1);
                        return;
                    }

                    var entries = new AddonMaster.SelectIconString(menu).Entries;
                    var index = PanelText.Find(entries.Select(e => e.Text).ToList(), PanelText.MammetNothing);
                    if (index >= 0)
                        entries[index].Select();
                    return;
                }

                if (buyStopped != null)
                    notes.Add(tanksBought > 0
                        ? $"Bought {tanksBought} ceruleum tanks ({tanksCost:N0} credits), then stopped: {buyStopped}."
                        : $"No tanks bought: {buyStopped}.");
                else if (tanksBought > 0)
                    notes.Add($"Bought {tanksBought} ceruleum tanks ({tanksCost:N0} company credits).");
                Next(now);
                return;
            }
        }
    }

    /// <summary>Stop buying, say why in the trip's outcome, and close the shop.</summary>
    private void StopBuying(DateTime now, string reason)
    {
        Service.Log.Information("Argus: unattended trip: stopped buying tanks: {Reason}", reason);
        buyStopped = reason;
        buyStep = BuyStep.Close;
        stepSince = now;
    }

    /// <summary>The nearest workshop mammet (by its NPC row, so any workshop and language).</summary>
    private static IGameObject? FindMammet()
    {
        var player = Service.ObjectTable.LocalPlayer;
        if (player == null)
            return null;

        return Service.ObjectTable
            .Where(o => o.ObjectKind == ObjectKind.EventNpc && o.BaseId == MammetNpc && o.IsTargetable)
            .OrderBy(o => Vector3.Distance(o.Position, player.Position))
            .FirstOrDefault();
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

        if (Reach(now, FindByName(PanelNameRow), "Voyage Control Panel") == false)
            Fail(reachError ?? "could not open the Voyage Control Panel");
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

    /// <summary>
    /// The panel part is over: put back the kits taken and not used, and top the bags back up to the tank stock (the
    /// voyages just burned some): from the chest in the same visit, then the mammet for the rest (<see cref="AfterChest"/>).
    /// Tanks stay in the bags, which is where the stock is kept.
    /// </summary>
    private void Finish(DateTime now, string result)
    {
        panelResult = result;
        moves.Clear();
        var kits = TripRules.ToPutBack(kitsBefore, PartsInterop.Carried(Supplies.MagitekRepairMaterialsItem));
        if (kitsTaken > 0 && kits > 0)
            moves.Enqueue((Supplies.MagitekRepairMaterialsItem, kits, false));
        tanksAsked = TripRules.ToTake(plugin.Config.TankStock, PartsInterop.Carried(Supplies.CeruleumTankItem));
        chestCheckedForTanks = false;
        if (tanksAsked > 0)
            moves.Enqueue((Supplies.CeruleumTankItem, tanksAsked, true));
        if (moves.Count > 0)
        {
            chestStep = ChestStep.Open;
            Begin(Phase.ReturningSupplies, now);
            return;
        }

        End(result, true);
    }

    /// <summary>
    /// Walk to an object and use it. Null while under way (the caller watches for the window it opens), false with
    /// <see cref="reachError"/> when it is not there or does not open.
    /// </summary>
    private bool? Reach(DateTime now, IGameObject? obj, string what)
    {
        if (now - stepSince > ReachTimeout)
        {
            reachError = $"could not open the {what}";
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
            reachError = $"the {what} did not open";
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
        if (notes.Count > 0)
            outcome = $"{outcome} {string.Join(" ", notes)}";
        notes.Clear();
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
