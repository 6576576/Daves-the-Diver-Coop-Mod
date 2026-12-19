// Dev-only plugin for test copies of the game. Never ship it to players.
//
// Problem: the game saves into %USERPROFILE%\AppData\LocalLow\nexon\DAVE THE DIVER\SteamSData\<account>
// AND writes every save to Steam Cloud (SaveLoadManagerBase.WriteOnCloud / CopyFileToCloud /
// WriteAllAutoSaveOnCloud via SteamRemoteStorage.FileWriteAsync). A test copy started from another
// folder still uses the same app id, account and save folder, so a test bot that dives and autosaves
// would overwrite the owner's real progress, locally and in the cloud.
//
// Fix:
//  1. Redirect SaveSystem.GetSaveFolder / GetDemoSaveFolder to ...\CoopTestSData\<account>.
//  2. Report a zero cloud quota (every game cloud path returns early on pnTotalBytes == 0),
//     report cloud as disabled, and block every SteamRemoteStorage write/delete/forget call outright.
using System;
using System.IO;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace DaveTheDiverCoop.Dev;

[BepInPlugin("dev.davethedivercoop.savesandbox", "Coop test save sandbox", "1.0.0")]
public sealed class SaveSandbox : BaseUnityPlugin
{
    internal static BepInEx.Logging.ManualLogSource Log;
    internal static string Root;

    private void Awake()
    {
        Log = Logger;
        Root = Path.Combine(Application.persistentDataPath, "CoopTestSData");
        var harmony = new Harmony("dev.davethedivercoop.savesandbox");
        var save = AccessTools.TypeByName("DR.Save.SaveSystem");
        harmony.Patch(AccessTools.Method(save, "GetSaveFolder"), postfix: new HarmonyMethod(typeof(SaveSandbox), nameof(Redirect)));
        harmony.Patch(AccessTools.Method(save, "GetDemoSaveFolder"), postfix: new HarmonyMethod(typeof(SaveSandbox), nameof(Redirect)));

        var rs = AccessTools.TypeByName("Steamworks.SteamRemoteStorage");
        var blocked = 0;
        foreach (var m in rs.GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            var n = m.Name;
            if (n == "GetQuota")
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(SaveSandbox), nameof(ZeroQuota)));
            else if (n == "IsCloudEnabledForApp" || n == "IsCloudEnabledForAccount")
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(SaveSandbox), nameof(ReturnFalse)));
            else if (n.StartsWith("FileWrite") || n == "FileDelete" || n == "FileForget" || n == "FileShare" ||
                     n == "BeginFileWriteBatch" || n == "EndFileWriteBatch" || n == "SetSyncPlatforms" ||
                     n == "SetCloudEnabledForApp" || n.StartsWith("UGC") || n.StartsWith("Publish"))
            {
                harmony.Patch(m, prefix: new HarmonyMethod(typeof(SaveSandbox), nameof(Block)));
                blocked++;
            }
        }
        Log.LogInfo($"Save sandbox ON: saves go to {Root}\\<account>, Steam Cloud quota=0, {blocked} cloud write methods blocked");
    }

    private static void Redirect(ref string __result)
    {
        // Original: <persistentDataPath>/SteamSData/<account> (or SData). Keep the last part (account).
        var leaf = Path.GetFileName(__result.TrimEnd('/', '\\'));
        if (leaf == "SData" || leaf == "SteamSData")
            leaf = "default";
        __result = Path.Combine(Root, leaf);
    }

    private static bool ZeroQuota(ref ulong pnTotalBytes, ref ulong puAvailableBytes, ref bool __result)
    {
        pnTotalBytes = 0;
        puAvailableBytes = 0;
        __result = false;
        return false;
    }

    private static bool ReturnFalse(ref bool __result)
    {
        __result = false;
        return false;
    }

    private static int _blockedLogs;

    private static bool Block(MethodBase __originalMethod)
    {
        if (_blockedLogs++ < 20)
            Log.LogWarning($"Save sandbox blocked SteamRemoteStorage.{__originalMethod.Name}");
        return false; // return value stays default (false / 0 / default handle)
    }
}
