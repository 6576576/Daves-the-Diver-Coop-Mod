using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace DaveTheDiverCoop;

// When Dave finishes any action (a knife swing, a pickup) the game resets his
// harpoon. On player 2's copied harpoon bolt that reset crashes, the crash
// aborts the "action finished" step, and player 2 stays stuck "attacking"
// forever. Catch the crash so the rest of the step completes, and log which
// part of player 2's bolt is missing so it can be fixed properly.
internal static class HarpoonResetGuard
{
    private static int _caught;
    private static bool _compared;

    private static bool IsNull(object o) => o == null || (o is UnityEngine.Object u && u == null);

    private static IEnumerable<FieldInfo> AllFields(Type type)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (var t = type; t != null && t != typeof(MonoBehaviour) && t != typeof(object); t = t.BaseType)
            foreach (var f in t.GetFields(flags))
                yield return f;
    }

    private static void Prefix() => HitTrace.Gated("enter harpoon reset");

    private static Exception Finalizer(HarpoonProjectile __instance, Exception __exception)
    {
        HitTrace.Gated("leave harpoon reset");
        if (__exception == null)
            return null;
        if (_caught++ < 5)
            Plugin.Logger.LogWarning($"Harpoon reset crashed on {__instance?.name}; skipped the rest so the action can finish ({__exception.GetType().Name})");
        if (!_compared)
        {
            _compared = true;
            CompareWithPlayerOne(__instance);
        }
        return null;
    }

    private static void CompareWithPlayerOne(HarpoonProjectile broken)
    {
        try
        {
            var p1 = SecondDiver.Player1;
            var good = p1?.GetComponent<InstanceItemInventory>()?.harpoonHandler?.harpoonProjectile;
            if (good == null || broken == null || good.Ptr() == broken.Ptr())
            {
                Plugin.Logger.LogInfo("Harpoon compare: no healthy bolt to compare with");
                return;
            }
            var missing = new List<string>();
            foreach (var field in AllFields(typeof(HarpoonProjectile)))
            {
                if (field.FieldType.IsValueType)
                    continue;
                object a, b;
                try
                {
                    a = field.GetValue(good);
                    b = field.GetValue(broken);
                }
                catch
                {
                    continue;
                }
                if (!IsNull(a) && IsNull(b))
                    missing.Add(field.Name);
            }
            Plugin.Logger.LogInfo($"Harpoon compare: player 2's bolt is missing {missing.Count} thing(s) player 1's has: {string.Join(", ", missing)}");
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"Harpoon compare failed: {exception.Message}");
        }
    }

    // Player 2's copied bolt is missing a few of its own parts (rigidbody,
    // head collider, attach constraint) because the game fills those in at
    // start-up. Point each one at the matching part of the copy.
    internal static void FillMissing(HarpoonProjectile good, HarpoonProjectile copy)
    {
        if (good == null || copy == null)
            return;
        var filled = new List<string>();
        foreach (var field in AllFields(typeof(HarpoonProjectile)))
        {
            if (!typeof(Component).IsAssignableFrom(field.FieldType) || field.IsInitOnly)
                continue;
            try
            {
                if (!IsNull(field.GetValue(copy)))
                    continue;
                if (field.GetValue(good) is not Component part || part == null || !part.transform.IsChildOf(good.transform))
                    continue;
                var path = RelativePath(good.transform, part.transform);
                var target = path.Length == 0 ? copy.transform : copy.transform.Find(path);
                if (target == null)
                    continue;
                var match = target.GetComponent(part.GetType()) ?? target.GetComponent(field.FieldType);
                if (match == null || !field.FieldType.IsInstanceOfType(match))
                    continue;
                field.SetValue(copy, match);
                filled.Add(field.Name);
            }
            catch (Exception exception)
            {
                filled.Add($"{field.Name}(failed: {exception.Message})");
            }
        }
        Plugin.Logger.LogInfo($"Own harpoon: filled in {filled.Count} missing part(s) on player 2's bolt: {string.Join(", ", filled)}");
    }

    private static string RelativePath(Transform root, Transform child)
    {
        var parts = new List<string>();
        for (var t = child; t != null && t != root; t = t.parent)
            parts.Insert(0, t.name);
        return string.Join("/", parts);
    }
}
