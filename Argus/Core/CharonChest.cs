using System;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;

namespace Argus.Core;

/// <summary>
/// Moves items between the player's bags and the Free Company chest through Charon (<c>Charon.Chest.RequestFetch</c>
/// and <c>Charon.Chest.RequestDeposit</c>, contract in <c>D:\Dev\Charon\Charon\Ipc\ChestContentsIpc.cs</c>), with the
/// chest window open. Charon refuses both while its "Let other plugins take from and put into the FC chest" setting
/// (FLEET > FC Chest, <c>ChestIpcExecuteEnabled</c>) is off, which is its default. Busy and status cover both
/// directions (one move queue). Fetch with hq=false takes any quality; deposit with hq=false puts NQ only.
/// </summary>
internal sealed class CharonChest
{
    private readonly ICallGateSubscriber<uint, int, bool, bool> fetch;
    private readonly ICallGateSubscriber<uint, int, bool, bool> deposit;
    private readonly ICallGateSubscriber<bool> busy;
    private readonly ICallGateSubscriber<string> status;

    public CharonChest(IDalamudPluginInterface pluginInterface)
    {
        fetch = pluginInterface.GetIpcSubscriber<uint, int, bool, bool>("Charon.Chest.RequestFetch");
        deposit = pluginInterface.GetIpcSubscriber<uint, int, bool, bool>("Charon.Chest.RequestDeposit");
        busy = pluginInterface.GetIpcSubscriber<bool>("Charon.Chest.FetchBusy");
        status = pluginInterface.GetIpcSubscriber<string>("Charon.Chest.FetchStatus");
    }

    public string? LastError { get; private set; }

    /// <summary>Take <paramref name="quantity"/> NQ of an item out of the chest. False with <see cref="LastError"/> when refused.</summary>
    public bool Take(uint itemId, int quantity) => Ask(fetch, "take", itemId, quantity);

    /// <summary>Put <paramref name="quantity"/> NQ of an item into the chest. False with <see cref="LastError"/> when refused.</summary>
    public bool Put(uint itemId, int quantity) => Ask(deposit, "put back", itemId, quantity);

    /// <summary>Charon is still moving items; false when it is done or not loaded.</summary>
    public bool Busy()
    {
        try
        {
            return busy.InvokeFunc();
        }
        catch (IpcError)
        {
            return false;
        }
    }

    /// <summary>Charon's own line about its last chest move, for the log.</summary>
    public string Status()
    {
        try
        {
            return status.InvokeFunc();
        }
        catch (IpcError)
        {
            return string.Empty;
        }
    }

    private bool Ask(ICallGateSubscriber<uint, int, bool, bool> gate, string what, uint itemId, int quantity)
    {
        LastError = null;
        try
        {
            var before = Status();
            if (gate.InvokeFunc(itemId, quantity, false))
            {
                Service.Log.Information("Argus: asked Charon to {What} {Quantity} of item {Item}", what, quantity, itemId);
                return true;
            }

            // Charon's status line is its last chest move: a refusal for a reason rewrites it, while the setting
            // being off leaves it as it was (Charon's ChestContentsIpc).
            var line = Status();
            LastError = line != before && !string.IsNullOrWhiteSpace(line)
                ? $"Charon refused: {line}"
                : "Charon refused"
                  + (string.IsNullOrWhiteSpace(line) ? string.Empty : $" (its last chest note: {line})")
                  + ". Is \"Let other plugins take from and put into the FC chest\" on (Charon, FLEET > FC Chest)?";
        }
        catch (IpcNotReadyError)
        {
            LastError = "Charon is not loaded (or too old to move items into the chest).";
        }
        catch (Exception ex)
        {
            Service.Log.Warning(ex, "Argus: asking Charon to {What} items failed", what);
            LastError = "Asking Charon failed; see the log.";
        }

        Service.Log.Information("Argus: Charon chest request refused: {Reason}", LastError);
        return false;
    }
}
