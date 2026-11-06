using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;

namespace Argus.Core.Game;

/// <summary>
/// The parts of Lifestream's IPC the unattended trip uses (Lifestream 2.6.0.12, <c>IPC/IPCProvider.cs</c>, fetched
/// 2026-11-06). <c>EnqueuePropertyShortcut(FC, Enter_workshop)</c> teleports to the FC estate, walks the recorded path
/// to the door, enters, walks the recorded path to the workshop door and picks "Move to the company workshop"; it
/// walks only when the FC house's path to the entrance is recorded in Lifestream (per character).
///
/// <para>Lifestream's enums and path record are copied here by value: Dalamud converts IPC arguments of another
/// assembly's types through JSON, so the numbers and field names are what has to match.</para>
/// </summary>
internal sealed class LifestreamIpc
{
    /// <summary>Lifestream's <c>TaskPropertyShortcut.PropertyType</c>.</summary>
    private enum PropertyType
    {
        Auto,
        Home,
        FC,
        Apartment,
        Inn,
        Shared_Estate,
    }

    /// <summary>Lifestream's <c>HouseEnterMode</c>.</summary>
    private enum HouseEnterMode
    {
        None,
        Walk_to_door,
        Enter_house,
        Enter_workshop,
    }

    /// <summary>The fields of Lifestream's <c>HousePathData</c> the trip reads.</summary>
    private sealed class HousePathData
    {
        public List<Vector3> PathToEntrance = new();
        public List<Vector3> PathToWorkshop = new();
    }

    private readonly ICallGateSubscriber<bool> isBusy;
    private readonly ICallGateSubscriber<object> abort;
    private readonly ICallGateSubscriber<PropertyType, HouseEnterMode?, object> enqueueProperty;
    private readonly ICallGateSubscriber<bool?> hasFcHouse;
    private readonly ICallGateSubscriber<ulong, (HousePathData? Private, HousePathData? Fc)> housePaths;
    private readonly ICallGateSubscriber<List<Vector3>, bool?, float?, float?, object> moveEx;

    public LifestreamIpc(IDalamudPluginInterface pluginInterface)
    {
        isBusy = pluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy");
        abort = pluginInterface.GetIpcSubscriber<object>("Lifestream.Abort");
        enqueueProperty = pluginInterface.GetIpcSubscriber<PropertyType, HouseEnterMode?, object>("Lifestream.EnqueuePropertyShortcut");
        hasFcHouse = pluginInterface.GetIpcSubscriber<bool?>("Lifestream.HasFreeCompanyHouse");
        housePaths = pluginInterface.GetIpcSubscriber<ulong, (HousePathData?, HousePathData?)>("Lifestream.GetHousePathData");
        moveEx = pluginInterface.GetIpcSubscriber<List<Vector3>, bool?, float?, float?, object>("Lifestream.MoveEx");
    }

    /// <summary>Lifestream is travelling or walking; null when it is not loaded.</summary>
    public bool? IsBusy()
    {
        try
        {
            return isBusy.InvokeFunc();
        }
        catch (IpcError)
        {
            return null;
        }
    }

    /// <summary>
    /// Why Lifestream cannot take this character into its FC workshop, or null when it can (or cannot be asked:
    /// then the trip finds out on the way).
    /// </summary>
    public string? WorkshopBlocker(ulong contentId)
    {
        try
        {
            if (hasFcHouse.InvokeFunc() == false)
                return "Lifestream knows no Free Company house for this character";
            var fc = housePaths.InvokeFunc(contentId).Fc;
            if (fc == null || fc.PathToEntrance.Count == 0)
                return "record the FC house's path to the entrance in Lifestream (House registration)";
            return null;
        }
        catch (IpcNotReadyError)
        {
            return "Lifestream is not loaded";
        }
        catch (Exception ex)
        {
            Service.Log.Debug(ex, "Argus: reading Lifestream's house paths failed");
            return null;
        }
    }

    /// <summary>Teleport to the FC estate and walk into its workshop. False when Lifestream is missing or busy.</summary>
    public bool GoToWorkshop()
    {
        try
        {
            if (isBusy.InvokeFunc())
                return false;
            enqueueProperty.InvokeAction(PropertyType.FC, HouseEnterMode.Enter_workshop);
            return true;
        }
        catch (IpcError ex)
        {
            Service.Log.Warning(ex, "Argus: asking Lifestream to go to the workshop failed");
            return false;
        }
    }

    /// <summary>Walk straight to a point, stopping within <paramref name="stopWithin"/> yalms of it.</summary>
    public bool WalkTo(Vector3 point, float stopWithin)
    {
        try
        {
            moveEx.InvokeAction(new List<Vector3> { point }, true, stopWithin, 0.25f);
            return true;
        }
        catch (IpcError ex)
        {
            Service.Log.Warning(ex, "Argus: asking Lifestream to walk failed");
            return false;
        }
    }

    public void Abort()
    {
        try
        {
            abort.InvokeAction();
        }
        catch (IpcError)
        {
        }
    }
}
