using System;
using DR.AI;
using HarmonyLib;
using UnityEngine;

namespace DaveTheDiverCoop;

// Some game events (like landing a catch) tell the camera to "go back to the
// player", sometimes snapping instantly. With two divers that makes the view
// jump to one of them and then slide back to the middle. While the co-op
// camera is following, send those requests to the midpoint instead, and turn
// instant snaps into normal movement.
//
// In split-screen mode, CameraManager belongs strictly to Player 1: block any
// target, second-target, dummy-target, zoom, or shake request originating from
// Player 2 (including P2's harpoon hits/fights, gun LaserPoint sights, and P2's
// Animator SMB aim/fight zoom calls) so P1's camera never shifts toward P2.
internal static class CameraGuard
{
    private static int _logs;
    internal static int P2HarpoonHookDepth;
    internal static int P2HarpoonReleaseDepth;
    internal static int P2LaserDepth;

    internal static bool InP2CameraContext =>
        SecondDiver.InPlayer2Turn || P2HarpoonHookDepth > 0 || P2HarpoonReleaseDepth > 0 || P2LaserDepth > 0;

    internal static bool IsDiver(Transform target)
    {
        if (target == null)
            return false;
        var p1 = SecondDiver.Player1;
        var p2 = SecondDiver.Player2;
        return (p1 != null && target.Ptr() == p1.transform.Ptr()) ||
               (p2 != null && (target.Ptr() == p2.transform.Ptr() || target.IsChildOf(p2.transform)));
    }

    internal static bool IsPlayer2(Transform target)
    {
        if (target == null)
            return false;
        var p2 = SecondDiver.Player2;
        return p2 != null && (target.Ptr() == p2.transform.Ptr() || target.IsChildOf(p2.transform));
    }

    internal static HarpoonProjectile GetP2HarpoonProjectile()
    {
        var p2 = SecondDiver.Player2;
        if (p2 == null)
            return null;
        try
        {
            return p2.GetComponent<InstanceItemInventory>()?.harpoonHandler?.harpoonProjectile;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsP2HarpoonProjectile(Transform tr)
    {
        if (tr == null)
            return false;
        var p2Proj = GetP2HarpoonProjectile();
        if (p2Proj == null)
            return false;
        return tr.Ptr() == p2Proj.transform.Ptr() || tr.IsChildOf(p2Proj.transform);
    }

    internal static bool IsP1HarpoonFighting()
    {
        var p1 = SecondDiver.Player1;
        if (p1 == null)
            return false;
        try
        {
            return p1.ContainInvincibleReason(InvincibleCallerType.HarpoonFight);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsActiveBossTransform(Transform target)
    {
        if (target == null || !BossCoop.InBossFight)
            return false;
        try
        {
            if (BossScene.Current != null && BossScene.Current.Boss != null)
            {
                var bossTr = BossScene.Current.Boss.transform;
                if (target.Ptr() == bossTr.Ptr() || target.IsChildOf(bossTr))
                    return true;
            }
            if (target.GetComponentInParent<BossControllerBase>() != null)
                return true;
        }
        catch { }
        return false;
    }

    // True when a camera target in split-screen belongs to Player 2 (P2 itself,
    // P2's harpoon bolt / hooked fish, P2's gun LaserPoint, or a non-boss world
    // object triggered near P2 while P1 is elsewhere).
    internal static bool IsP2OwnedOrNearP2Only(Transform target)
    {
        if (!SplitScreenCamera.Active)
            return false;
        if (InP2CameraContext)
            return true;
        if (target == null)
            return false;
        if (IsPlayer2(target) || IsP2HarpoonProjectile(target))
            return true;

        // Check if target is currently hooked by P2's harpoon projectile.
        var p2Proj = GetP2HarpoonProjectile();
        if (p2Proj != null)
        {
            try
            {
                var hooked = p2Proj.HookedObject;
                if (hooked != null && (target.Ptr() == hooked.transform.Ptr() || target.IsChildOf(hooked.transform)))
                    return true;
            }
            catch { }
        }

        // Check if target is a CatchableObject / FishAISystem hooked by P2's projectile.
        try
        {
            var catchable = target.GetComponent<CatchableObject>() ?? target.GetComponentInParent<CatchableObject>();
            if (catchable != null)
            {
                var projTr = catchable.ProjectileInfo.projectileTransform;
                if (projTr != null && IsP2HarpoonProjectile(projTr))
                    return true;
            }
        }
        catch { }

        // Check if target is a LaserPoint cameraTarget belonging to P2.
        try
        {
            var lp = target.GetComponentInParent<LaserPoint>();
            if (lp != null && IsPlayer2(lp.transform))
                return true;
        }
        catch { }

        // Distance-based isolation for world objects (fish, gimmicks, berries, ani-clip targets)
        // when P1 and P2 are separated, excluding active Boss transforms and story cutscenes.
        if (!StoryCoop.InStory && !BossCoop.InBossCutscene && !IsActiveBossTransform(target))
        {
            var p1 = SecondDiver.Player1;
            var p2 = SecondDiver.Player2;
            if (p1 != null && p2 != null)
            {
                var d1 = Vector2.Distance(target.position, p1.transform.position);
                var d2 = Vector2.Distance(target.position, p2.transform.position);
                if (d2 + 0.5f < d1 && (d1 > 8f || (HarpoonFight.Player2Fighting && !IsP1HarpoonFighting())))
                    return true;
            }
        }

        return false;
    }

    internal static bool IsP2PositionOnly(Vector3 pos)
    {
        if (!SplitScreenCamera.Active)
            return false;
        if (InP2CameraContext)
            return true;
        if (StoryCoop.InStory || BossCoop.InBossCutscene)
            return false;
        var p1 = SecondDiver.Player1;
        var p2 = SecondDiver.Player2;
        if (p1 == null || p2 == null)
            return false;
        var d1 = Vector2.Distance(pos, p1.transform.position);
        var d2 = Vector2.Distance(pos, p2.transform.position);
        return d2 + 0.5f < d1 && d1 > 8f;
    }

    internal static bool ShouldBlockP2Hijack(Transform target) =>
        SplitScreenCamera.Active && IsP2OwnedOrNearP2Only(target);

    // Returns true when the request was redirected to the midpoint.
    internal static bool Redirect(string what, ref Transform target)
    {
        if (StoryCoop.InStory || SplitScreenCamera.Active)
            return false;
        var anchor = CoopCamera.AnchorTransform;
        var redirect = SecondDiver.Player2 != null && CoopCamera.Following && anchor != null && IsDiver(target);
        Log(what, target, redirect);
        if (redirect)
            target = anchor;
        return redirect;
    }

    internal static void Log(string what, Transform target, bool redirected)
    {
        if (SecondDiver.Player2 == null || _logs++ > 40)
            return;
        Plugin.Logger.LogInfo($"Camera request: {what} target={target?.name ?? "none"} player2Turn={SecondDiver.InPlayer2Turn} {(redirected ? "-> midpoint" : "")} (frame {Time.frameCount})");
    }
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.ChangeTarget))]
internal static class CameraGuardChangeTarget
{
    private static bool Prefix(ref Transform __0)
    {
        if (CameraGuard.ShouldBlockP2Hijack(__0))
        {
            CameraGuard.Log("change target (blocked P2 in split-screen)", __0, false);
            return false;
        }
        if (CoopCamera.AnchorTransform != null && __0 != null && __0.Ptr() == CoopCamera.AnchorTransform.Ptr())
            return true; // the mod's own call
        CameraGuard.Redirect("change target", ref __0);
        return true;
    }
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.ChangeTargetReset))]
internal static class CameraGuardChangeTargetReset
{
    private static bool Prefix(global::CameraManager __instance, ref Transform __0)
    {
        if (CameraGuard.ShouldBlockP2Hijack(__0))
        {
            CameraGuard.Log("change target + snap (blocked P2 in split-screen)", __0, false);
            return false;
        }
        if (!CameraGuard.Redirect("change target + snap", ref __0))
            return true;
        __instance.ChangeTarget(__0); // follow the midpoint without snapping
        return false;
    }
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.ChangeTargetAndMoveSpeed))]
internal static class CameraGuardChangeTargetSpeed
{
    private static bool Prefix(ref Transform __0)
    {
        if (CameraGuard.ShouldBlockP2Hijack(__0))
        {
            CameraGuard.Log("change target + speed (blocked P2 in split-screen)", __0, false);
            return false;
        }
        CameraGuard.Redirect("change target + speed", ref __0);
        return true;
    }
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.StartDummyCameraTarget))]
internal static class CameraGuardStartDummy
{
    private static bool Prefix(Vector3 __0)
    {
        if (CameraGuard.IsP2PositionOnly(__0))
        {
            CameraGuard.Log($"start dummy target {__0} (blocked P2 in split-screen)", null, false);
            return false;
        }
        return true;
    }
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.EndDummyCameraTarget))]
internal static class CameraGuardEndDummy
{
    private static bool Prefix(ref Transform __0)
    {
        if (CameraGuard.ShouldBlockP2Hijack(__0))
        {
            CameraGuard.Log("end temporary target (blocked P2 in split-screen)", __0, false);
            return false;
        }
        CameraGuard.Redirect("end temporary target", ref __0);
        return true;
    }
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.SetCameraPositionToTarget))]
internal static class CameraGuardSetPosition
{
    private static bool Prefix(Transform __0)
    {
        if (SplitScreenCamera.Active)
        {
            var block = CameraGuard.ShouldBlockP2Hijack(__0);
            CameraGuard.Log("move camera to target", __0, block);
            return !block;
        }
        var skip = SecondDiver.Player2 != null && CoopCamera.Following && CameraGuard.IsDiver(__0);
        CameraGuard.Log("move camera to target", __0, skip);
        return !skip;
    }
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.InstantlyMoveTo))]
internal static class CameraGuardInstantMove
{
    private static bool Prefix(Vector2 __0)
    {
        if (SplitScreenCamera.Active)
        {
            var block = CameraGuard.IsP2PositionOnly(__0);
            CameraGuard.Log($"instant move to {__0}", null, block);
            return !block;
        }
        var skip = SecondDiver.Player2 != null && CoopCamera.Following;
        CameraGuard.Log($"instant move to {__0}", null, skip);
        return !skip;
    }
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.ForceUpdateCamera))]
internal static class CameraGuardForceUpdate
{
    private static void Prefix() => CameraGuard.Log("force update", null, false);
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.AddSecondTarget))]
internal static class CameraGuardAddSecond
{
    private static bool Prefix(Transform __0)
    {
        if (CameraGuard.ShouldBlockP2Hijack(__0))
        {
            CameraGuard.Log("add second target (blocked P2 in split-screen)", __0, false);
            return false;
        }
        CameraGuard.Log("add second target", __0, false);
        return true;
    }
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.RemoveSecondTarget))]
internal static class CameraGuardRemoveSecond
{
    private static bool Prefix(global::CameraManager __instance)
    {
        if (SplitScreenCamera.Active && CameraGuard.InP2CameraContext)
        {
            var cur = __instance.SecondTargetTransform;
            if (cur != null && !CameraGuard.IsP2OwnedOrNearP2Only(cur))
                return false;
        }
        CameraGuard.Log("remove second target", null, false);
        return true;
    }
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.Shake), new[] { typeof(float), typeof(float), typeof(float), typeof(bool) })]
internal static class CameraGuardShake
{
    private static bool Prefix(float __0, float __1)
    {
        if (SplitScreenCamera.Active &&
            (CameraGuard.InP2CameraContext || (HarpoonFight.Player2Fighting && !CameraGuard.IsP1HarpoonFighting())))
        {
            SplitScreenCamera.ShakeP2(Mathf.Min(__0, 0.35f), __1);
            return false;
        }
        HitTrace.Gated("enter camera shake");
        CameraGuard.Log("shake", null, false);
        return true;
    }

    private static void Postfix() => HitTrace.Gated("leave camera shake");
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.StopShake))]
internal static class CameraGuardStopShake
{
    private static bool Prefix() =>
        !(SplitScreenCamera.Active && CameraGuard.InP2CameraContext);
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.ReleaseZoomState))]
internal static class CameraGuardReleaseZoom
{
    private static bool Prefix() =>
        !(SplitScreenCamera.Active && CameraGuard.InP2CameraContext);
}

// Block P2's own aim / fight / interaction zoom calls from zooming P1's camera in split-screen.
[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.StartActionAimZoom))]
internal static class CameraGuardP2StartAimZoom
{
    private static bool Prefix(PlayerCharacter __instance) =>
        !(SplitScreenCamera.Active && SecondDiver.IsPlayer2(__instance));
}

[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.AimZoomAndDampingTime), new Type[0])]
internal static class CameraGuardP2AimZoom0
{
    private static bool Prefix(PlayerCharacter __instance) =>
        !(SplitScreenCamera.Active && SecondDiver.IsPlayer2(__instance));
}

[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.AimZoomAndDampingTime), new[] { typeof(float), typeof(float) })]
internal static class CameraGuardP2AimZoom2
{
    private static bool Prefix(PlayerCharacter __instance) =>
        !(SplitScreenCamera.Active && SecondDiver.IsPlayer2(__instance));
}

[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.FightZoomAndDampingTime))]
internal static class CameraGuardP2FightZoom
{
    private static bool Prefix(PlayerCharacter __instance) =>
        !(SplitScreenCamera.Active && SecondDiver.IsPlayer2(__instance));
}

[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.InteractionZoomAndDampingTime))]
internal static class CameraGuardP2InteractZoom
{
    private static bool Prefix(PlayerCharacter __instance) =>
        !(SplitScreenCamera.Active && SecondDiver.IsPlayer2(__instance));
}

[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.ReleaseActionAimZoom))]
internal static class CameraGuardP2ReleaseAimZoom
{
    private static bool Prefix(PlayerCharacter __instance) =>
        !(SplitScreenCamera.Active && SecondDiver.IsPlayer2(__instance));
}

[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.ReleaseZoomAndDampingTime))]
internal static class CameraGuardP2ReleaseZoom
{
    private static bool Prefix(PlayerCharacter __instance) =>
        !(SplitScreenCamera.Active && SecondDiver.IsPlayer2(__instance));
}

// Tag fish harpoon hook/release callbacks belonging to P2's harpoon so AddSecondTarget,
// Shake, StopShake, and RemoveSecondTarget never touch P1's camera.
[HarmonyPatch(typeof(FishAISystem), nameof(FishAISystem.HookedByProjectile))]
internal static class CameraGuardFishHooked
{
    private static void Prefix(ProjectileInfo __0, ref bool __state)
    {
        __state = SplitScreenCamera.Active && CameraGuard.IsP2HarpoonProjectile(__0.projectileTransform);
        if (__state)
            CameraGuard.P2HarpoonHookDepth++;
    }

    private static void Finalizer(bool __state)
    {
        if (__state && CameraGuard.P2HarpoonHookDepth > 0)
            CameraGuard.P2HarpoonHookDepth--;
    }
}

[HarmonyPatch(typeof(FishAISystem), nameof(FishAISystem.OnLoseFromProjectile))]
internal static class CameraGuardFishLose
{
    private static void Prefix(FishAISystem __instance, ref bool __state)
    {
        __state = SplitScreenCamera.Active && __instance != null &&
                  CameraGuard.IsP2HarpoonProjectile(__instance.ProjectileInfo.projectileTransform);
        if (__state)
            CameraGuard.P2HarpoonReleaseDepth++;
    }

    private static void Finalizer(bool __state)
    {
        if (__state && CameraGuard.P2HarpoonReleaseDepth > 0)
            CameraGuard.P2HarpoonReleaseDepth--;
    }
}

[HarmonyPatch(typeof(FishAISystem), nameof(FishAISystem.OnEnterEscapeMode))]
internal static class CameraGuardFishEscape
{
    private static void Prefix(FishAISystem __instance, ref bool __state)
    {
        __state = SplitScreenCamera.Active && __instance != null &&
                  CameraGuard.IsP2HarpoonProjectile(__instance.ProjectileInfo.projectileTransform);
        if (__state)
            CameraGuard.P2HarpoonReleaseDepth++;
    }

    private static void Finalizer(bool __state)
    {
        if (__state && CameraGuard.P2HarpoonReleaseDepth > 0)
            CameraGuard.P2HarpoonReleaseDepth--;
    }
}

[HarmonyPatch(typeof(HarpoonProjectile), nameof(HarpoonProjectile.SoftReset))]
internal static class CameraGuardHarpoonSoftReset
{
    private static void Prefix(HarpoonProjectile __instance, ref bool __state)
    {
        __state = SplitScreenCamera.Active && __instance != null &&
                  CameraGuard.IsP2HarpoonProjectile(__instance.transform);
        if (__state)
            CameraGuard.P2HarpoonReleaseDepth++;
    }

    private static void Finalizer(bool __state)
    {
        if (__state && CameraGuard.P2HarpoonReleaseDepth > 0)
            CameraGuard.P2HarpoonReleaseDepth--;
    }
}

// Keep P2's gun LaserPoint sight from adding/removing CameraManager.SecondTarget.
[HarmonyPatch(typeof(LaserPoint), "OnEnable")]
internal static class CameraGuardLaserOnEnable
{
    private static void Prefix(LaserPoint __instance, ref bool __state)
    {
        __state = SplitScreenCamera.Active && __instance != null && CameraGuard.IsPlayer2(__instance.transform);
        if (__state)
            CameraGuard.P2LaserDepth++;
    }

    private static void Finalizer(bool __state)
    {
        if (__state && CameraGuard.P2LaserDepth > 0)
            CameraGuard.P2LaserDepth--;
    }
}

[HarmonyPatch(typeof(LaserPoint), "OnDisable")]
internal static class CameraGuardLaserOnDisable
{
    private static void Prefix(LaserPoint __instance, ref bool __state)
    {
        __state = SplitScreenCamera.Active && __instance != null && CameraGuard.IsPlayer2(__instance.transform);
        if (__state)
            CameraGuard.P2LaserDepth++;
    }

    private static void Finalizer(bool __state)
    {
        if (__state && CameraGuard.P2LaserDepth > 0)
            CameraGuard.P2LaserDepth--;
    }
}

// The game's camera step would otherwise drag the view toward its own stale
// target (where player 1 was); undo it right after it runs.
[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.CameraUpdate_Impl))]
internal static class CameraHoldAfterUpdate
{
    private static void Postfix()
    {
        if (!SplitScreenCamera.Active)
            CoopCamera.HoldPosition();
    }
}

[HarmonyPatch(typeof(global::CameraManager), nameof(global::CameraManager.FixedUpdate))]
internal static class CameraHoldAfterFixedUpdate
{
    private static void Postfix()
    {
        if (!SplitScreenCamera.Active)
            CoopCamera.HoldPosition();
    }
}
