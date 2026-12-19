using System;
using AniClipEvents;
using HarmonyLib;
using SA.BOSS;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace DaveTheDiverCoop;

// Problem: Boss fights had multiple co-op gaps:
//  1. Legacy bosses (BossControllerBase / BossSceneManager / Boss_* scenes)
//     were not detected by InBossFight.
//  2. Only InvincibleCallerType.Boss was synced; LegacyBoss, BossSceneJob,
//     BossDead, and Sequence could leave P2 vulnerable during cutscenes or
//     stuck invincible afterward.
//  3. InBossCutscene only checked IsInAngryCutScene, missing BossSceneJob,
//     LegacyBoss, CameraManager.IsManualZoomControl, CutsceneUI, and boss
//     camera pans; Giant Squid death teleports could leave P2 behind.
//  4. Hardcoded InGameManager.playerCharacter references in BossWolffish
//     (chew/spit trigger), BossMantisShrimp (cachedPlayer), SASnappingTurtle
//     (_neckController), and Sulong QTE (IsQTEAvailable / SulongQTE0Start).
//  5. In-place boss retries (PlayerCharacter.OnRevive) did not teleport,
//     refill, unlock, or reset P2Oxygen._ending for P2.
internal static class BossCoop
{
    private const float TeleportSyncDistance = 8f;
    private static readonly Vector3 SideOffset = new(-1.5f, 0f, 0f);

    private static readonly InvincibleCallerType[] SyncedInvincibleFlags =
    {
        InvincibleCallerType.Boss,
        InvincibleCallerType.LegacyBoss,
        InvincibleCallerType.BossSceneJob,
        InvincibleCallerType.BossDead,
        InvincibleCallerType.Sequence
    };

    private static float _nextRetarget;
    private static float _nextLegacyScan;
    private static string _lastLegacyScanScene = string.Empty;
    private static BossControllerBase _cachedLegacyBoss;
    private static BossSceneManager _cachedLegacyBossSceneMgr;
    private static int _logs;
    private static BossScene _lastBossScene;
    private static bool _wasRetrySynced;
    private static bool _wasInBossFight;
    private static bool _wasInBossCutscene;
    private static bool _haveLastP1Pos;
    private static Vector3 _lastP1Pos;
    private static bool _p1Reviving;
    private static PlayerCharacter.ReviveState _lastReviveState = PlayerCharacter.ReviveState.None;

    internal static bool InBossFight
    {
        get
        {
            try
            {
                if (BossScene.Current != null && BossScene.Current.gameObject.activeInHierarchy)
                    return true;
                if (Singleton<InGameManager>.hasInstance && Singleton<InGameManager>.Instance.CurrentBossScene?.Value != null)
                    return true;

                var sceneName = SceneManager.GetActiveScene().name ?? string.Empty;
                if (sceneName.StartsWith("Boss_", StringComparison.OrdinalIgnoreCase))
                    return true;

                if (sceneName != _lastLegacyScanScene)
                {
                    _lastLegacyScanScene = sceneName;
                    _cachedLegacyBoss = null;
                    _cachedLegacyBossSceneMgr = null;
                    _nextLegacyScan = 0f;
                }

                if (_cachedLegacyBoss != null && _cachedLegacyBoss.gameObject.activeInHierarchy && !_cachedLegacyBoss.IsDeadBoss())
                    return true;
                if (_cachedLegacyBossSceneMgr != null && _cachedLegacyBossSceneMgr.gameObject.activeInHierarchy)
                    return true;

                if (Time.realtimeSinceStartup >= _nextLegacyScan)
                {
                    _nextLegacyScan = Time.realtimeSinceStartup + 0.5f;
                    _cachedLegacyBoss = Object.FindFirstObjectByType<BossControllerBase>();
                    _cachedLegacyBossSceneMgr = Object.FindFirstObjectByType<BossSceneManager>();
                    if (_cachedLegacyBoss != null && _cachedLegacyBoss.gameObject.activeInHierarchy && !_cachedLegacyBoss.IsDeadBoss())
                        return true;
                    if (_cachedLegacyBossSceneMgr != null && _cachedLegacyBossSceneMgr.gameObject.activeInHierarchy)
                        return true;
                }
            }
            catch { }
            return false;
        }
    }

    internal static bool InBossCutscene
    {
        get
        {
            if (!InBossFight)
                return false;
            try
            {
                var bs = BossScene.Current;
                if (bs != null && bs.Boss != null && bs.Boss.IsInAngryCutScene)
                    return true;

                var p1 = SecondDiver.Player1 ??
                         (Singleton<InGameManager>.hasInstance ? Singleton<InGameManager>.Instance.playerCharacter : null);
                if (p1 != null &&
                    (p1.ContainInvincibleReason(InvincibleCallerType.BossSceneJob) ||
                     p1.ContainInvincibleReason(InvincibleCallerType.LegacyBoss)))
                    return true;

                var cam = Singleton<CameraManager>.hasInstance ? Singleton<CameraManager>.Instance : null;
                if (cam != null && cam.IsManualZoomControl)
                    return true;

                if (Singleton<MainCanvasManager>.hasInstance)
                {
                    var cutUI = Singleton<MainCanvasManager>.Instance.CutsceneUI;
                    if (cutUI != null && cutUI.Root != null && cutUI.Root.gameObject.activeInHierarchy)
                        return true;
                }

                if (cam != null && InBossFight)
                {
                    var primary = cam.PrimaryTargetTransform;
                    if (primary != null)
                    {
                        var p2 = SecondDiver.Player2;
                        var anchor = CoopCamera.AnchorTransform;
                        var isDiverOrAnchor =
                            (p1 != null && primary.Ptr() == p1.transform.Ptr()) ||
                            (p2 != null && primary.Ptr() == p2.transform.Ptr()) ||
                            (anchor != null && primary.Ptr() == anchor.Ptr());
                        if (!isDiverOrAnchor)
                            return true;
                    }
                }
            }
            catch { }
            return false;
        }
    }

    internal static PlayerCharacter NearestAliveDiver(Vector3 from)
    {
        var p1 = SecondDiver.Player1;
        var p2 = SecondDiver.Player2;
        if (p1 == null) return p2;
        if (p2 == null) return p1;
        var alive1 = !p1.IsDead();
        var alive2 = !p2.IsDead();
        if (alive1 && !alive2) return p1;
        if (alive2 && !alive1) return p2;
        var d1 = Vector2.SqrMagnitude(p1.transform.position - from);
        var d2 = Vector2.SqrMagnitude(p2.transform.position - from);
        return d2 < d1 ? p2 : p1;
    }

    internal static void RetargetNow()
    {
        _nextLegacyScan = 0f;
        _nextRetarget = Time.realtimeSinceStartup + 0.4f;
        RetargetBosses();
    }

    internal static void OnPlayer1Revive(PlayerCharacter p1, Transform spawn)
    {
        var p2 = SecondDiver.Player2;
        if (p1 == null || p2 == null)
            return;
        try { _p1Reviving = p1.corRevive != null; } catch { _p1Reviving = false; }
        var anchorPos = spawn != null ? spawn.position : p1.transform.position;
        SyncP2ForRevive(p1, p2, anchorPos, "OnRevive");
    }

    internal static void Tick()
    {
        var p1 = SecondDiver.Player1;
        var p2 = SecondDiver.Player2;
        if (p1 == null || p2 == null)
        {
            _lastBossScene = null;
            _wasRetrySynced = false;
            _wasInBossFight = false;
            _wasInBossCutscene = false;
            _haveLastP1Pos = false;
            _p1Reviving = false;
            _lastReviveState = PlayerCharacter.ReviveState.None;
            return;
        }

        // Track P1's in-place revive coroutine (fade-out -> teleport -> fade-in)
        // so P2 stays topped up during fade and snaps beside P1 when revive completes.
        try
        {
            var reviveState = p1.GetReviveStateRP != null
                ? p1.GetReviveStateRP.Value
                : PlayerCharacter.ReviveState.None;
            if (reviveState != PlayerCharacter.ReviveState.None)
            {
                _p1Reviving = true;
                if (p2.BreathHandler != null && p2.BreathHandler.HP < p2.BreathHandler.MaxHP)
                    p2.BreathHandler.HP = p2.BreathHandler.MaxHP;
                if (reviveState == PlayerCharacter.ReviveState.FadeInStart &&
                    _lastReviveState != PlayerCharacter.ReviveState.FadeInStart)
                {
                    SyncP2ForRevive(p1, p2, p1.transform.position, "revive fade-in");
                }
            }
            else if (_p1Reviving)
            {
                _p1Reviving = false;
                SyncP2ForRevive(p1, p2, p1.transform.position, "revive complete");
            }
            _lastReviveState = reviveState;
        }
        catch { }

        var bs = BossScene.Current;
        if (bs != _lastBossScene)
        {
            _lastBossScene = bs;
            _wasRetrySynced = false;
            if (bs != null)
                Plugin.Logger.LogInfo($"Boss co-op: active in boss scene {bs.name} (boss={bs.Boss?.name ?? "legacy"}, retry={bs.IsRetryState})");
        }

        var inBoss = InBossFight;
        if (!inBoss)
        {
            if (_wasInBossFight)
            {
                _wasInBossFight = false;
                SyncInvincibilityFlags(p1, p2);
                if (_wasInBossCutscene && Vector2.Distance(p1.transform.position, p2.transform.position) > TeleportSyncDistance)
                    TeleportP2BesideP1(p1, p2, "boss fight ended");
            }
            _wasInBossCutscene = false;
            _haveLastP1Pos = false;
            return;
        }
        _wasInBossFight = true;

        // Sync all 5 boss invincibility flags from P1 to P2.
        SyncInvincibilityFlags(p1, p2);

        // Keep P2 beside P1 if P1 teleports suddenly (e.g., Giant Squid death
        // StartBossFadeInOut -> clearInitPosition) or if a boss cutscene ends
        // with P1 > 8m away from P2.
        var p1Pos = p1.transform.position;
        var inCutscene = InBossCutscene;
        if (_haveLastP1Pos && Vector2.Distance(_lastP1Pos, p1Pos) > TeleportSyncDistance)
        {
            TeleportP2BesideP1(p1, p2, "P1 boss teleport");
        }
        else if (_wasInBossCutscene && !inCutscene &&
                 Vector2.Distance(p1Pos, p2.transform.position) > TeleportSyncDistance)
        {
            TeleportP2BesideP1(p1, p2, "boss cutscene ended");
        }
        _lastP1Pos = p1Pos;
        _haveLastP1Pos = true;
        _wasInBossCutscene = inCutscene;

        // On scene-reload boss retry, keep P2 right next to P1 with a full tank.
        if (bs != null && bs.IsRetryState && !_wasRetrySynced)
        {
            _wasRetrySynced = true;
            SyncP2ForRevive(p1, p2, p1Pos, "boss scene retry");
        }

        // Retarget active bosses toward the nearest alive diver every 0.4 s.
        if (Time.realtimeSinceStartup < _nextRetarget)
            return;
        _nextRetarget = Time.realtimeSinceStartup + 0.4f;
        RetargetBosses();
    }

    private static void SyncInvincibilityFlags(PlayerCharacter p1, PlayerCharacter p2)
    {
        for (var i = 0; i < SyncedInvincibleFlags.Length; i++)
        {
            var flag = SyncedInvincibleFlags[i];
            try
            {
                var p1Inv = p1.ContainInvincibleReason(flag);
                var p2Inv = p2.ContainInvincibleReason(flag);
                if (p1Inv != p2Inv)
                    p2.SetInvincible(flag, p1Inv);
            }
            catch { }
        }
    }

    private static void TeleportP2BesideP1(PlayerCharacter p1, PlayerCharacter p2, string reason)
    {
        if (p1 == null || p2 == null)
            return;
        TeleportP2To(p2, p1.transform.position + SideOffset, reason);
    }

    private static void TeleportP2To(PlayerCharacter p2, Vector3 targetPos, string reason)
    {
        if (p2 == null)
            return;
        try
        {
            var pos = new Vector3(targetPos.x, targetPos.y, p2.transform.position.z);
            p2.transform.position = pos;
            var rb = p2.GetComponent<Rigidbody2D>();
            if (rb != null)
            {
                rb.position = pos;
                rb.velocity = Vector2.zero;
            }
            if (p2.Controller2D != null)
            {
                try { p2.Controller2D.SetPosition(pos); } catch { }
                try { p2.Controller2D.ResetVelocity(); } catch { }
            }
            Plugin.Logger.LogInfo($"Boss co-op: teleported Player 2 beside Player 1 ({reason}) at {pos}");
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"Boss co-op teleport ({reason}): {exception.Message}");
        }
    }

    private static void SyncP2ForRevive(PlayerCharacter p1, PlayerCharacter p2, Vector3 p1AnchorPos, string reason)
    {
        if (p2 == null)
            return;
        try
        {
            TeleportP2To(p2, p1AnchorPos + SideOffset, reason);

            if (p2.BreathHandler != null)
            {
                try { p2.BreathHandler.SetHazardHPDamage(0f); } catch { }
                p2.BreathHandler.HP = p2.BreathHandler.MaxHP;
                try { p2.BreathHandler.UpdateUIInfo(p2.BreathHandler.HP); } catch { }
            }

            // Clear invincibility flags and any lingering die/damageable flags.
            try { p2.SetRemoveAllInvincible(); } catch { }
            if (p2.GetDamageable != null)
            {
                try { p2.GetDamageable.CanNotDamaged = false; } catch { }
                try { p2.GetDamageable.SetDieFlag(false); } catch { }
            }

            // Clear movement/action/cutscene/QTE locks.
            try { if (p2.IsMoveLocked) p2.UnlockMove(); } catch { }
            try { p2.LockMoveX(false); } catch { }
            try { p2.SetLockMoveDir(Vector2.zero); } catch { }
            try { if (p2.IsActionLock) p2.SetActionLock(false); } catch { }
            try { if (p2.InForceWaterWayActionLocker != null) p2.InForceWaterWayActionLocker.enabled = false; } catch { }
            try { if (p2.bossGardonActionLocker != null) p2.bossGardonActionLocker.enabled = false; } catch { }
            try { if (p2.actionLockByOnMoveToGoal != null) p2.actionLockByOnMoveToGoal.SetEnable(false); } catch { }
            try { if (p2.Locker != null) p2.Locker.SetEnable(false); } catch { }
            try { p2.ForceReleaseCommonQTE(); } catch { }
            try { p2.DetachFollowing(); } catch { }
            try { p2.IsFreezed = false; } catch { }
            try { if (p2.Controller2D != null) p2.Controller2D.ChangeRigidBodyType(RigidbodyType2D.Dynamic); } catch { }
            try { p2.SetSpriteEnable(true); } catch { }
            if (p2.bodyRenderer != null)
                p2.bodyRenderer.enabled = true;

            P2Oxygen.ResetEnding();
            _lastP1Pos = p1AnchorPos;
            _haveLastP1Pos = true;
            Plugin.Logger.LogInfo($"Boss co-op: synced Player 2 for revive ({reason}), O2={p2.BreathHandler?.HP:F0}/{p2.BreathHandler?.MaxHP:F0}");
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"Boss co-op revive sync ({reason}): {exception.Message}");
        }
    }

    private static void RetargetBosses()
    {
        try
        {
            var bs = BossScene.Current;
            if (bs != null && bs.Boss != null)
                RetargetObject(bs.Boss.gameObject);

            foreach (var legacy in Object.FindObjectsByType<BossControllerBase>(FindObjectsSortMode.None))
            {
                if (legacy != null && legacy.gameObject.activeInHierarchy && !legacy.IsDeadBoss())
                    RetargetObject(legacy.gameObject);
            }

            foreach (var mantis in Object.FindObjectsByType<BossMantisShrimpController>(FindObjectsSortMode.None))
            {
                if (mantis != null && mantis.gameObject.activeInHierarchy)
                    RetargetObject(mantis.gameObject);
            }

            foreach (var turtle in Object.FindObjectsByType<SASnappingTurtle>(FindObjectsSortMode.None))
            {
                if (turtle != null && turtle.gameObject.activeInHierarchy)
                    RetargetObject(turtle.gameObject);
            }

            foreach (var neck in Object.FindObjectsByType<SnappingTurtleNeckController>(FindObjectsSortMode.None))
            {
                if (neck != null && neck.gameObject.activeInHierarchy)
                    RetargetSnappingTurtleNeck(neck);
            }
        }
        catch (Exception exception)
        {
            if (_logs++ < 10)
                Plugin.Logger.LogWarning($"Boss co-op retarget: {exception.Message}");
        }
    }

    private static void RetargetObject(GameObject bossObj)
    {
        var nearest = NearestAliveDiver(bossObj.transform.position);
        if (nearest == null)
            return;

        var hasTarget = bossObj.GetComponent<HasTargetMono>() ?? bossObj.GetComponentInChildren<HasTargetMono>(true);
        if (hasTarget != null && hasTarget.Target != nearest.transform)
        {
            hasTarget.Target = nearest.transform;
            if (_logs++ < 15)
                Plugin.Logger.LogInfo($"Boss co-op: {bossObj.name} target -> {(nearest == SecondDiver.Player2 ? "Player 2" : "Player 1")}");
        }

        var ai = bossObj.GetComponent<DR.AI.SABaseFishSystem>() ?? bossObj.GetComponentInChildren<DR.AI.SABaseFishSystem>(true);
        if (ai != null && ai.Target != nearest.transform)
            ai.SetTarget(nearest.transform);

        var mantis = bossObj.GetComponent<BossMantisShrimpController>() ?? bossObj.GetComponentInChildren<BossMantisShrimpController>(true);
        if (mantis != null && mantis.cachedPlayer != nearest && IsMantisSafeToRetarget(mantis))
        {
            mantis.cachedPlayer = nearest;
            if (_logs++ < 15)
                Plugin.Logger.LogInfo($"Boss co-op: {bossObj.name} cachedPlayer -> {(nearest == SecondDiver.Player2 ? "Player 2" : "Player 1")}");
        }

        var turtle = bossObj.GetComponent<SASnappingTurtle>() ?? bossObj.GetComponentInChildren<SASnappingTurtle>(true);
        if (turtle != null)
        {
            var neck = turtle._neckController ?? turtle.GetComponentInChildren<SnappingTurtleNeckController>(true);
            if (neck != null)
                RetargetSnappingTurtleNeck(neck, nearest);
        }
    }

    private static void RetargetSnappingTurtleNeck(SnappingTurtleNeckController neck, PlayerCharacter nearest = null)
    {
        if (neck == null)
            return;
        nearest ??= NearestAliveDiver(neck.transform.position);
        if (nearest == null)
            return;
        if (neck._targetTransform != nearest.transform)
        {
            neck.SetTarget(nearest.transform);
            if (_logs++ < 15)
                Plugin.Logger.LogInfo($"Boss co-op: {neck.name} neck target -> {(nearest == SecondDiver.Player2 ? "Player 2" : "Player 1")}");
        }
    }

    private static bool IsMantisSafeToRetarget(BossMantisShrimpController mantis)
    {
        if (mantis == null)
            return false;
        // Never swap cachedPlayer while forced waterway is active; WaterWayOff()
        // calls cachedPlayer.ExitForceWater().
        if (mantis.waterWayCollider2d != null && mantis.waterWayCollider2d.enabled)
            return false;
        // Never swap cachedPlayer while the iron-ball crane anchor QTE is active.
        if (mantis.anchor_activeByPounding != null &&
            mantis.anchor_activeByPounding.CurrentState != CraneAnchor.State.Hide)
            return false;
        if (mantis.cachedPlayer != null &&
            mantis.cachedPlayer.grabHandler != null &&
            mantis.cachedPlayer.grabHandler.IsGrabbing)
            return false;
        var anim = mantis.GetAnimator;
        if (anim != null && anim.isActiveAndEnabled && anim.runtimeAnimatorController != null && anim.layerCount > 0)
        {
            var state = anim.GetCurrentAnimatorStateInfo(0);
            if (state.IsName(BossMantisShrimpController.State.Pounding) ||
                state.IsName(BossMantisShrimpController.State.Straight_Ready) ||
                state.IsName(BossMantisShrimpController.State.Straight_A_02) ||
                state.IsName(BossMantisShrimpController.State.Straight_A_03))
                return false;
        }
        return true;
    }
}

// Wolf Eel's chew/spit trigger (BossWolffishControlTrigger) fires
// FireChewSpitTriggerEvent() which hardcodes InGameManager.playerCharacter
// (AttachPlayerToBoss, HitPlayerChewSpitDamage, BossStartSpitPlayer,
// BossEndSpitPlayer). Block P2 colliders so P2 touching Wolf Eel's mouth
// never hijacks, hides, or chews P1.
[HarmonyPatch(typeof(BossWolffishControlTrigger), "OnTriggerEnter2D")]
internal static class BossWolffishTriggerEnterPatch
{
    private static int _blockedLogs;

    private static bool Prefix(BossWolffishControlTrigger __instance, Collider2D __0)
    {
        if (__0 == null)
            return true;
        var pc = __0.GetComponentInParent<PlayerCharacter>();
        if (pc != null && SecondDiver.IsPlayer2(pc))
        {
            if (_blockedLogs++ < 5)
                Plugin.Logger.LogInfo($"Boss co-op: ignored P2 entering Wolf Eel trigger {__instance?.name} to avoid hijacking P1");
            return false;
        }
        return true;
    }
}

[HarmonyPatch(typeof(BossWolffishControlTrigger), "OnTriggerExit2D")]
internal static class BossWolffishTriggerExitPatch
{
    private static bool Prefix(Collider2D __0)
    {
        if (__0 == null)
            return true;
        var pc = __0.GetComponentInParent<PlayerCharacter>();
        return pc == null || !SecondDiver.IsPlayer2(pc);
    }
}

// Sulong QTE stick check hardcodes InGameManager.playerCharacter.grabHandler;
// also allow P2 grabbing "SulongQTEStick" to satisfy the condition.
[HarmonyPatch(typeof(IsQTEAvailable), nameof(IsQTEAvailable.IsOn))]
internal static class BossSulongQTEAvailablePatch
{
    private static void Postfix(IsQTEAvailable __instance, ref bool __result)
    {
        if (__result || __instance == null ||
            __instance.qteType != IsQTEAvailable.SpecificQTEType.SulongBiteQTECheck)
            return;
        var p2 = SecondDiver.Player2;
        if (p2 == null || p2.IsDead())
            return;
        var grab = p2.grabHandler;
        if (grab == null || !grab.IsGrabbing || grab.grabObject == null)
            return;
        if (grab.grabObject.gameObject.name.Contains("SulongQTEStick"))
            __result = true;
    }
}

// When Sulong's QTE starts, release and hide the SulongQTEStick if P2 is the
// diver holding it (mirroring SulongQTE0Start.Fire for P1).
[HarmonyPatch(typeof(SulongQTE0Start), nameof(SulongQTE0Start.Fire))]
internal static class BossSulongQTEStartPatch
{
    private static void Postfix()
    {
        var p2 = SecondDiver.Player2;
        if (p2 == null)
            return;
        var grab = p2.grabHandler;
        if (grab == null || grab.grabObject == null)
            return;
        var stickObj = grab.grabObject.gameObject;
        if (stickObj != null && stickObj.name.Contains("SulongQTEStick"))
        {
            grab.GrabRelease();
            stickObj.SetActive(false);
        }
    }
}

// In-place boss retries call PlayerCharacter.OnRevive(spawn, flipState) (all
// overloads funnel here). Sync P2 beside P1 with full oxygen, cleared locks
// and invincibility flags, and P2Oxygen.ResetEnding().
[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.OnRevive), new[] { typeof(Transform), typeof(FlipState) })]
internal static class BossCoopPlayerRevivePatch
{
    private static void Postfix(PlayerCharacter __instance, Transform __0)
    {
        if (__instance == null || SecondDiver.IsPlayer2(__instance))
            return;
        BossCoop.OnPlayer1Revive(__instance, __0);
    }
}

[HarmonyPatch(typeof(BossWolffishController), nameof(BossWolffishController.OnTakeDamage))]
internal static class BossCoopDamageTrace
{
    // Diagnostic trace hook (disabled unless EnableTraceHooks=true in Plugin.cs).
    private static int _hits;
    private static void Postfix(BossWolffishController __instance)
    {
        if (SecondDiver.Player2 != null && _hits++ < 3)
            Plugin.Logger.LogInfo($"Boss co-op: {__instance?.name} took damage (HP={__instance?.CurrentBossHP}/{__instance?.bossMaxHP})");
    }
}
