using System.Reflection;
using HarmonyLib;

namespace SER_AI;

public static class UnityPatches
{
    private static Harmony? _harmony;

    public static void Patch()
    {
        try
        {
            _harmony = new Harmony("ser.ai.unity");
            _harmony.PatchAll(Assembly.GetExecutingAssembly());
            BotLog.Info("Unity", "Patches applied successfully.");
        }
        catch (Exception ex)
        {
            BotLog.Error("Unity.Patches", ex);
        }
    }

    [HarmonyPatch(typeof(UnityEngine.Random), nameof(UnityEngine.Random.Range), typeof(float), typeof(float))]
    [HarmonyPrefix]
    private static bool RangePrefix(float minInclusive, float maxInclusive, ref float __result)
    {
        __result = minInclusive;
        return false; // Skip original method
    }

    [HarmonyPatch(typeof(UnityEngine.Random), nameof(UnityEngine.Random.Range), typeof(int), typeof(int))]
    [HarmonyPrefix]
    private static bool RangeIntPrefix(int minInclusive, int maxExclusive, ref int __result)
    {
        __result = minInclusive;
        return false; // Skip original method
    }

    [HarmonyPatch(typeof(UnityEngine.Application), "get_isBatchMode")]
    [HarmonyPrefix]
    private static bool GetIsBatchMode(ref bool __result)
    {
        __result = true;
        return false;
    }
    
    [HarmonyPatch(typeof(UnityEngine.Application), "get_isPlaying")]
    [HarmonyPrefix]
    private static bool GetIsPlaying(ref bool __result)
    {
        __result = false;
        return false;
    }

    [HarmonyPatch(typeof(UnityEngine.Debug), nameof(UnityEngine.Debug.Log), typeof(object))]
    [HarmonyPrefix]
    private static bool LogPrefix(object message)
    {
        BotLog.Info("Unity", message?.ToString() ?? string.Empty);
        return false;
    }
    
    [HarmonyPatch(typeof(UnityEngine.Debug), nameof(UnityEngine.Debug.LogWarning), typeof(object))]
    [HarmonyPrefix]
    private static bool LogWarningPrefix(object message)
    {
        BotLog.Warning("Unity", message?.ToString() ?? string.Empty);
        return false;
    }
    
    [HarmonyPatch(typeof(UnityEngine.Debug), nameof(UnityEngine.Debug.LogError), typeof(object))]
    [HarmonyPrefix]
    private static bool LogErrorPrefix(object message)
    {
        BotLog.Error("Unity", message?.ToString() ?? string.Empty);
        return false;
    }

    [HarmonyPatch(typeof(UnityEngine.Mathf), nameof(UnityEngine.Mathf.FloorToInt), typeof(float))]
    [HarmonyPrefix]
    private static bool FloorToIntPrefix(float f, ref int __result)
    {
        __result = (int)Math.Floor(f);
        return false;
    }

    [HarmonyPatch(typeof(UnityEngine.Mathf), nameof(UnityEngine.Mathf.CeilToInt), typeof(float))]
    [HarmonyPrefix]
    private static bool CeilToIntPrefix(float f, ref int __result)
    {
        __result = (int)Math.Ceiling(f);
        return false;
    }

    [HarmonyPatch(typeof(UnityEngine.Mathf), nameof(UnityEngine.Mathf.RoundToInt), typeof(float))]
    [HarmonyPrefix]
    private static bool RoundToIntPrefix(float f, ref int __result)
    {
        __result = (int)Math.Round(f);
        return false;
    }
    
    [HarmonyPatch(typeof(UnityEngine.Mathf), nameof(UnityEngine.Mathf.Abs), typeof(float))]
    [HarmonyPrefix]
    private static bool AbsPrefix(float f, ref float __result)
    {
        __result = Math.Abs(f);
        return false;
    }

    [HarmonyPatch(typeof(UnityEngine.Mathf), nameof(UnityEngine.Mathf.Floor), typeof(float))]
    [HarmonyPrefix]
    private static bool FloorPrefix(float f, ref float __result)
    {
        __result = (float)Math.Floor(f);
        return false;
    }

    [HarmonyPatch(typeof(UnityEngine.Mathf), nameof(UnityEngine.Mathf.Ceil), typeof(float))]
    [HarmonyPrefix]
    private static bool CeilPrefix(float f, ref float __result)
    {
        __result = (float)Math.Ceiling(f);
        return false;
    }

    [HarmonyPatch(typeof(UnityEngine.Mathf), nameof(UnityEngine.Mathf.Round), typeof(float))]
    [HarmonyPrefix]
    private static bool RoundPrefix(float f, ref float __result)
    {
        __result = (float)Math.Round(f);
        return false;
    }

    [HarmonyPatch(typeof(UnityEngine.Mathf), nameof(UnityEngine.Mathf.Sqrt), typeof(float))]
    [HarmonyPrefix]
    private static bool SqrtPrefix(float f, ref float __result)
    {
        __result = (float)Math.Sqrt(f);
        return false;
    }

    [HarmonyPatch(typeof(UnityEngine.Object), "get_name")]
    [HarmonyPrefix]
    private static bool GetNamePrefix(UnityEngine.Object __instance, ref string __result)
    {
        __result = "MockObject";
        return false;
    }
}
