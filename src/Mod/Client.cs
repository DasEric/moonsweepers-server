using System;
using UnityEngine;

namespace MoonDedicated;

/// <summary>Taktgeber auf der Seite des Spielers.</summary>
public sealed class Client : MonoBehaviour
{
    public Client(IntPtr p) : base(p) { }

    private void Update()
    {
        try { Room.Pump(); ServerList.Pump(); Updates.Pump(); Export.Pump(); Construction.Pump(); }
        catch (Exception e) { Plugin.L.LogError(e); }
    }

    private void OnApplicationQuit() { Room.Client?.Dispose(); }
}
