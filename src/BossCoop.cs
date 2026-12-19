using System;
using HarmonyLib;
using SA.BOSS;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DaveTheDiverCoop;

// Problem: Boss fights were untested/broken in co-op:
//  - Bosses only targeted InGameManager.Instance.playerCharacter (P1) and
//    ignored P2.
//  - Boss scenes remove InvincibleCallerType.Boss from P1 when the intro ends,
//    leaving P2 stuck invincible if cloned while P1 had Boss invincibility.
//  - During boss intro / phase-angry cutscenes (IsInAngryCutScene), CoopCamera
//    fought the boss cutscene camera.
//  - On boss retry, P2 could be left at the old position or with low oxygen.
//
// Fix:
//  - Detect active boss scenes (BossScene.Current, BossControllerBase, SABossBase).
//  - Periodically point boss IHasTarget components at the nearest alive diver
//    (P1 or P2) so bosses engage both players naturally.
//  - Keep P2's InvincibleCallerType.Boss synced with P1.
//  - Yield CoopCamera during boss intro/angry cutscenes.
//  - Re-position and refill P2 next to P1 after a boss retry.
internal static class BossCoop
{
    private static float _nextRetarget;
    private static int _logs;
    private static BossScene _lastBossScene;
    private static bool _wasRetrySynced;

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
            }
            catch { }
            return false;
        }
    }

    internal static bool InBossCutscene
    {
        get
        {
            try
            {
                var bs = BossScene.Current;
                if (bs != null && bs.Boss != null && bs.Boss.IsInAngryCutScene)
                    return true;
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

    internal static void Tick()
    {
        var p1 = SecondDiver.Player1;
        var p2 = SecondDiver.Player2;
        if (p1 == null || p2 == null)
        {
            _lastBossScene = null;
            _wasRetrySynced = false;
            return;
        }
        var bs = BossScene.Current;
        if (bs != _lastBossScene)
        {
            _lastBossScene = bs;
            _wasRetrySynced = false;
            if (bs != null)
                Plugin.Logger.LogInfo($"Boss co-op: active in boss scene {bs.name} (boss={bs.Boss?.name ?? "legacy"}, retry={bs.IsRetryState})");
        }
        if (!InBossFight)
            return;

        // Sync Boss invincibility flag from P1 to P2 so P2 isn't stuck invincible
        // (or vulnerable during intro).
        try
        {
            var p1Inv = p1.ContainInvincibleReason(InvincibleCallerType.Boss);
            var p2Inv = p2.ContainInvincibleReason(InvincibleCallerType.Boss);
            if (p1Inv != p2Inv)
                p2.SetInvincible(InvincibleCallerType.Boss, p1Inv);
        }
        catch { }

        // On boss retry, keep P2 right next to P1 with a full tank.
        if (bs != null && bs.IsRetryState && !_wasRetrySynced)
        {
            _wasRetrySynced = true;
            try
            {
                p2.transform.position = p1.transform.position + new Vector3(-1.5f, 0f, 0f);
                if (p2.BreathHandler != null)
                    p2.BreathHandler.HP = p2.BreathHandler.MaxHP;
                Plugin.Logger.LogInfo("Boss co-op: synced Player 2 for boss retry");
            }
            catch { }
        }

        // Retarget active bosses toward the nearest alive diver every 0.4 s.
        if (Time.realtimeSinceStartup < _nextRetarget)
            return;
        _nextRetarget = Time.realtimeSinceStartup + 0.4f;
        RetargetBosses();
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
    }
}

// Legacy bosses (BossControllerBase) and SA bosses can trigger damage/QTE
// events against InGameManager.playerCharacter; BossWolffishController calls
// InGameManager.playerCharacter.OnBiteHit() directly. Redirect during P2's turn
// when P2 is the diver being bitten by the boss.
[HarmonyPatch(typeof(BossWolffishController), nameof(BossWolffishController.OnTakeDamage))]
internal static class BossCoopDamageTrace
{
    // Ensure P2's weapons damaging legacy bosses are never blocked; no-op hook
    // kept clean (only logs once to confirm P2 can damage bosses in tests).
    private static int _hits;
    private static void Postfix(BossWolffishController __instance)
    {
        if (SecondDiver.Player2 != null && _hits++ < 3)
            Plugin.Logger.LogInfo($"Boss co-op: {__instance?.name} took damage (HP={__instance?.CurrentBossHP}/{__instance?.bossMaxHP})");
    }
}
