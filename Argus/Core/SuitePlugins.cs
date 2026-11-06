using System.Collections.Generic;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;

namespace Argus.Core;

/// <summary>
/// The user's other automation plugins, through the suite's "stop after this run" contract (added to each of them
/// 2026-11-06 for the unattended trip): <c>&lt;Name&gt;.IsBusy</c> and <c>&lt;Name&gt;.RequestStopAfterRun</c>, both
/// <c>Func&lt;bool&gt;</c>. A request lets the plugin finish its run (a dungeon, a FATE, a synthesis, a node) and then
/// stop, never mid-duty; it is idempotent and does nothing to an idle plugin. A plugin that is not loaded, or does not
/// have the endpoint yet, does not answer and counts as idle. Mercury is left out: it automates nothing.
///
/// <para>Plugins that drive others are asked first (SealBreaker runs Theseus; Odysseus and Hephaestus start Demeter), and
/// the trip asks again every few seconds while anything is busy: a driver's restart of a plugin clears that plugin's
/// request, and the next ask catches it.</para>
/// </summary>
internal sealed class SuitePlugins
{
    public static readonly string[] Names =
        { "SealBreaker", "Odysseus", "Hephaestus", "Theseus", "Parcae", "Calypso", "Demeter", "Charon" };

    private readonly List<(string Name, ICallGateSubscriber<bool> IsBusy, ICallGateSubscriber<bool> StopAfterRun)> plugins = new();
    private string lastStopping = string.Empty;

    public SuitePlugins(IDalamudPluginInterface pluginInterface)
    {
        foreach (var name in Names)
        {
            plugins.Add((name,
                pluginInterface.GetIpcSubscriber<bool>($"{name}.IsBusy"),
                pluginInterface.GetIpcSubscriber<bool>($"{name}.RequestStopAfterRun")));
        }
    }

    /// <summary>Ask every plugin to stop after its current run. Returns the ones that were busy and agreed.</summary>
    public List<string> RequestStopAfterRun()
    {
        var stopping = new List<string>();
        foreach (var (name, _, stop) in plugins)
        {
            try
            {
                if (stop.InvokeFunc())
                    stopping.Add(name);
            }
            catch (IpcError)
            {
            }
        }

        var names = string.Join(", ", stopping);
        if (names != lastStopping && stopping.Count > 0)
            Service.Log.Information("Argus: asked {Names} to stop after their current run", names);
        lastStopping = names;
        return stopping;
    }

    /// <summary>The plugins that say they are still busy.</summary>
    public List<string> Busy()
    {
        var busy = new List<string>();
        foreach (var (name, isBusy, _) in plugins)
        {
            try
            {
                if (isBusy.InvokeFunc())
                    busy.Add(name);
            }
            catch (IpcError)
            {
            }
        }

        return busy;
    }
}
