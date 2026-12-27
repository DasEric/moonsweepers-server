using System;
using System.Reflection;
using BepInEx.Preloader.Core.Patching;
using BepInEx.Unity.Common;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Startup;

namespace MoonDedicated.Compat;

/// <summary>
/// BepInEx be.794 gibt an Il2CppInterop nur "6000.6.0" weiter und laesst das "f1" weg.
/// "6000.6.0" gilt dort als Alpha-Version, deshalb wird das alte Speicherlayout von Unity 6.5
/// gewaehlt und kein Plugin laedt ("Base class ... is value type"). Hier wird die vollstaendige
/// Version nachgetragen und das Layout neu ausgewaehlt. Spieldateien werden nicht veraendert.
/// </summary>
[PatcherPluginInfo("moondedicated.compat", "Moon Dedicated Compat", "1.0.0")]
public sealed class CompatPatcher : BasePatcher
{
    public override void Initialize()
    {
        try
        {
            var real = UnityInfo.Version;
            var runtime = Il2CppInteropRuntime.Instance;
            if (runtime.UnityVersion.Equals(real)) return;

            var old = runtime.UnityVersion;
            typeof(Il2CppInteropRuntime).GetProperty(nameof(Il2CppInteropRuntime.UnityVersion))!.SetValue(runtime, real);
            var recalc = typeof(UnityVersionHandler).GetMethod("RecalculateHandlers",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new MissingMethodException("UnityVersionHandler.RecalculateHandlers");
            recalc.Invoke(null, null);
            Log.LogInfo($"Unity-Version fuer Il2CppInterop korrigiert: {old} -> {real}");
        }
        catch (Exception e)
        {
            Log.LogError("Versionskorrektur fehlgeschlagen: " + e);
        }
    }
}
