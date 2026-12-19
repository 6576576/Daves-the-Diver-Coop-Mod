using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace DaveTheDiverCoop;

// Problem: Sharks that use QTEAble / QTEAbleWave (notably the Sawtooth Shark,
// Longnosesaw_Shark) or TryQTESkillRunner were never patched for co-op. In the
// upstream mod, Sawtooth's grab was put on GrabBlockList (disabling grabs for
// BOTH divers) because touching P2 ran QTEAble.OnQTECollisionEnter, which locked
// P1, hid the HUD, attached P1 to the shark, and opened the mash UI on P1.
//
// Fix:
//  - When QTEAble / QTEAbleWave grabs P1: allow it natively (unless the same
//    creature is already holding P2). P2 stays unlocked and can shoot the shark
//    to rescue P1; if the shark dies mid-QTE, P1 is cleanly released.
//  - When QTEAble / QTEAbleWave grabs P2: intercept OnQTECollisionEnter before
//    it touches P1 or the HUD, and hand the hold to P2Grab (so P2 gets a real
//    grab + mash bar while P1 stays free and the HUD stays visible).
//  - Redirect FireEvent / EndQTEState / OnFailDamager during P2's turn when the
//    QTEAble creature is targeting P2.
internal static class QteRedirect
{
    private static readonly HashSet<IntPtr> _onP2 = new();
    private static int _logs;

    internal static bool Targets(Component c)
    {
        if (c == null || _onP2.Count == 0)
            return false;
        if (_onP2.Contains(c.Ptr()))
            return true;
        try
        {
            var fish = c.GetComponentInParent<DR.AI.FishAISystem>(true);
            if (fish != null && _onP2.Contains(fish.Ptr()))
                return true;
            var q = fish != null ? fish.GetComponentInChildren<QTEAble>(true) : c.GetComponentInChildren<QTEAble>(true);
            if (q != null && _onP2.Contains(q.Ptr()))
                return true;
        }
        catch { }
        return false;
    }

    internal static void Clear(Component c)
    {
        if (c == null)
            return;
        _onP2.Remove(c.Ptr());
        try
        {
            var fish = c.GetComponentInParent<DR.AI.FishAISystem>(true);
            if (fish != null)
            {
                _onP2.Remove(fish.Ptr());
                foreach (var q in fish.GetComponentsInChildren<QTEAble>(true))
                    if (q != null) _onP2.Remove(q.Ptr());
                foreach (var qw in fish.GetComponentsInChildren<QTEAbleWave>(true))
                    if (qw != null) _onP2.Remove(qw.Ptr());
            }
        }
        catch { }
    }

    internal static void FinishOnP2(Transform creature, bool escaped)
    {
        if (creature == null)
            return;
        try
        {
            var qte = creature.GetComponentInChildren<QTEAble>(true);
            if (qte != null)
            {
                qte.cooltimerAfter.SetOff();
                qte.triggerEnableDelay.SetOff();
                qte.DisableQTETrigger();
                var fish = qte.AISystem;
                if (fish != null)
                {
                    fish.RemoveStateFlag(DR.AI.SABaseFishSystem.FlagState.InQTEState);
                    fish.EnableBiteDamager();
                    fish.SetTrigger(escaped
                        ? FishAnimatorTransitionController.Transition.UserQTESucces0
                        : FishAnimatorTransitionController.Transition.UserQTEFail0);
                }
                if (!escaped && SecondDiver.Player2 != null && qte.data?.damageData != null)
                {
                    var p2 = SecondDiver.Player2;
                    SecondDiver.BeginPlayer2Turn(p2);
                    try { qte.OnFailDamager(); }
                    catch { }
                    finally { SecondDiver.EndPlayer2Turn(p2); }
                }
                Clear(qte);
            }
            var qteWave = creature.GetComponentInChildren<QTEAbleWave>(true);
            if (qteWave != null)
            {
                qteWave.cooltimerAfter.SetOff();
                qteWave.DisableQTETrigger();
                var fish = qteWave.AISystem;
                if (fish != null)
                {
                    fish.RemoveStateFlag(DR.AI.SABaseFishSystem.FlagState.InQTEState);
                    fish.EnableBiteDamager();
                    fish.SetTrigger(escaped
                        ? FishAnimatorTransitionController.Transition.UserQTESucces0
                        : FishAnimatorTransitionController.Transition.UserQTEFail0);
                }
                Clear(qteWave);
            }
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"QTE P2 finish: {exception.Message}");
        }
    }

    internal static bool OnCollisionEnter(Component qte, MonoBehaviour targetMono, Action disableTrigger)
    {
        var p2 = SecondDiver.Player2;
        if (p2 == null || NoSharkGrab.TestOff || targetMono == null)
            return true;

        var isP2 = targetMono.Ptr() == p2.Ptr() || targetMono.transform.IsChildOf(p2.transform);
        // Defensive guard: if a QTE passes P1 while the creature is right on P2
        // and far from P1, never allow a remote grab on P1.
        if (!isP2 && SecondDiver.Player1 != null && !NoSharkGrab.IsHoldingP1(qte))
        {
            var d1 = Vector2.Distance(qte.transform.position, SecondDiver.Player1.transform.position);
            var d2 = Vector2.Distance(qte.transform.position, p2.transform.position);
            if (d1 > 8f && d2 < 5f)
                isP2 = true;
        }
        var fishName = NoSharkGrab.FishName(qte);

        if (NoSharkGrab.Blocked(fishName))
        {
            CoopTest.Record($"grab step 'QTEAble' by {fishName ?? "?"}: skipped (aimed at {(isP2 ? "P2" : "P1")}, block list)");
            return false;
        }

        if (!isP2)
        {
            // Don't let a creature already holding P2 grab P1 as well.
            if (P2Grab.HoldsBy(qte))
            {
                CoopTest.Record($"grab step 'QTEAble' by {fishName ?? "?"}: skipped (aimed at P1, already holding P2)");
                return false;
            }
            NoSharkGrab.MarkHoldingP1(qte);
            CoopTest.Record($"grab step 'QTEAble' by {fishName ?? "?"}: allowed (aimed at P1)");
            if (_logs++ < 30)
                Plugin.Logger.LogInfo($"QTE grab allowed on player 1: {fishName}");
            return true;
        }

        // Aimed at P2: check P2 eligibility before starting mod grab.
        if (p2.IsImmuneDamage || p2.IsDead() || !p2.IsAbleToQTE || P2Grab.Held)
            return false;

        CoopTest.Record($"grab step 'QTEAble' by {fishName ?? "?"}: skipped (aimed at P2)");
        if (P2Grab.Enabled)
        {
            _onP2.Add(qte.Ptr());
            var fish = qte.GetComponentInParent<DR.AI.FishAISystem>(true);
            if (fish != null)
                _onP2.Add(fish.Ptr());
            try { disableTrigger?.Invoke(); } catch { }
            P2Grab.TryBegin(qte, "QTEAble");
            if (_logs++ < 30)
                Plugin.Logger.LogInfo($"QTE grab on player 2 handled by mod: {fishName}");
        }
        return false;
    }
}

[HarmonyPatch(typeof(QTEAble), nameof(QTEAble.OnQTECollisionEnter))]
internal static class QteAbleCollisionPatch
{
    private static bool Prefix(QTEAble __instance, MonoBehaviour __0) =>
        QteRedirect.OnCollisionEnter(__instance, __0, () =>
        {
            __instance.DisableQTETrigger();
            __instance.cooltimerAfter.SetOff();
        });
}

[HarmonyPatch(typeof(QTEAble), nameof(QTEAble.FireEvent))]
internal static class QteAbleFireEventPatch
{
    private static void Prefix(QTEAble __instance, ref bool __state)
    {
        __state = false;
        if (SecondDiver.Player2 != null && !SecondDiver.InPlayer2Turn &&
            (QteRedirect.Targets(__instance) || P2Grab.HoldsBy(__instance)))
        {
            SecondDiver.BeginPlayer2Turn(SecondDiver.Player2);
            __state = true;
        }
    }

    private static void Postfix(bool __state)
    {
        if (__state && SecondDiver.Player2 != null)
            SecondDiver.EndPlayer2Turn(SecondDiver.Player2);
    }
}

[HarmonyPatch(typeof(QTEAble), nameof(QTEAble.EndQTEState))]
internal static class QteAbleEndPatch
{
    private static void Prefix(QTEAble __instance, ref bool __state)
    {
        __state = false;
        if (SecondDiver.Player2 != null && !SecondDiver.InPlayer2Turn &&
            (QteRedirect.Targets(__instance) || P2Grab.HoldsBy(__instance)))
        {
            SecondDiver.BeginPlayer2Turn(SecondDiver.Player2);
            __state = true;
        }
    }

    private static void Postfix(QTEAble __instance, bool __state)
    {
        if (__state && SecondDiver.Player2 != null)
            SecondDiver.EndPlayer2Turn(SecondDiver.Player2);
        QteRedirect.Clear(__instance);
        NoSharkGrab.ClearHoldingP1(__instance);
    }
}

[HarmonyPatch(typeof(QTEAbleWave), nameof(QTEAbleWave.OnQTECollisionEnter))]
internal static class QteAbleWaveCollisionPatch
{
    private static bool Prefix(QTEAbleWave __instance, MonoBehaviour __0) =>
        QteRedirect.OnCollisionEnter(__instance, __0, () =>
        {
            __instance.DisableQTETrigger();
            __instance.cooltimerAfter.SetOff();
        });
}

[HarmonyPatch(typeof(QTEAbleWave), nameof(QTEAbleWave.FireEvent))]
internal static class QteAbleWaveFireEventPatch
{
    private static void Prefix(QTEAbleWave __instance, ref bool __state)
    {
        __state = false;
        if (SecondDiver.Player2 != null && !SecondDiver.InPlayer2Turn &&
            (QteRedirect.Targets(__instance) || P2Grab.HoldsBy(__instance)))
        {
            SecondDiver.BeginPlayer2Turn(SecondDiver.Player2);
            __state = true;
        }
    }

    private static void Postfix(bool __state)
    {
        if (__state && SecondDiver.Player2 != null)
            SecondDiver.EndPlayer2Turn(SecondDiver.Player2);
    }
}

// TryQTESkillRunner: redirects P2 trigger hits to P2Grab instead of hijacking P1.
[HarmonyPatch(typeof(TryQTESkillRunner), nameof(TryQTESkillRunner.DoQTE))]
internal static class TryQteSkillRunnerPatch
{
    private static bool Prefix(TryQTESkillRunner __instance)
    {
        var p2 = SecondDiver.Player2;
        if (p2 == null || NoSharkGrab.TestOff)
            return true;
        var onP2 = !NoSharkGrab.IsHoldingP1(__instance) && NoSharkGrab.CloserToPlayer2(__instance);
        var fish = NoSharkGrab.FishName(__instance);
        if (!onP2)
        {
            if (P2Grab.HoldsBy(__instance))
                return false;
            return !NoSharkGrab.Blocked(fish);
        }
        if (NoSharkGrab.Blocked(fish))
            return false;
        if (P2Grab.Enabled && !P2Grab.Held)
        {
            CoopTest.Record($"grab step 'TryQTE' by {fish ?? "?"}: skipped (aimed at P2)");
            P2Grab.TryBegin(__instance, "TryQTE");
        }
        return false;
    }
}

// Clinging / wave-attack mobs (WaveAttackAIBehaviour / AttachAttackAIBehaviour /
// WMS_AttachComplete) hardcode Singleton<InGameManager>.Instance.playerCharacter
// (always P1) in OnUpdate() and snap their transform.position onto P1. If such a
// creature is targeting P2, block IsInRangeTrigger so it never teleports from P2
// straight onto P1 (it can still hurt P2 via normal body damage).
[HarmonyPatch(typeof(WaveAttackAIBehaviour), nameof(WaveAttackAIBehaviour.IsInRangeTrigger))]
internal static class WaveAttachNoP2TeleportPatch
{
    private static bool Prefix(DR.AI.SABaseFishSystem __0, ref bool __result)
    {
        var p2 = SecondDiver.Player2;
        if (p2 == null || __0 == null || NoSharkGrab.TestOff)
            return true;
        try
        {
            var target = __0.Target;
            if (target != null && GrabRedirect.TargetsPlayer2(target))
            {
                __result = false;
                return false;
            }
            var p1 = SecondDiver.Player1;
            if (p1 != null)
            {
                var d1 = Vector2.Distance(__0.transform.position, p1.transform.position);
                var d2 = Vector2.Distance(__0.transform.position, p2.transform.position);
                if (d1 > 8f && d2 < 5f)
                {
                    __result = false;
                    return false;
                }
            }
        }
        catch { }
        return true;
    }
}
