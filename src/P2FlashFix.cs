using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace DaveTheDiverCoop;

// Problem: Player 2 visibly flashed red/white whenever Player 1 was hit (even
// with no creature near Player 2), and bite damage events (DoDamageEvent) called
// base.player.OnBiteHit() on Player 1 when Player 2 was bitten.
//
// Root causes (from Mono decompile of PlayerCharacter.cs & DoDamageEvent.cs):
//  1. Shared Material: PlayerCharacter.SetHitColor / SetNormalColor / BlinkPlayer
//     mutate sr.material (EmissionColor / DiffuseBright) on m_CharacterBodySprites.
//     If Player 1 had already instantiated sr.material before cloning, Unity's
//     Instantiate() copied that same runtime Material reference onto Player 2's
//     SpriteRenderers. Until P2 accessed .material itself, every P1 hit flash
//     recolored P2's sprites too.
//  2. List<SpriteRenderer> m_CharacterBodySprites: RewireReferences only rewired
//     single UnityEngine.Object fields, not List<T> elements, so P2's list could
//     still reference P1's renderers.
//  3. AniClipEvents.DoDamageEvent.Fire calls base.player.OnBiteHit() (always P1)
//     even when hasTarget.Target is P2.
internal static class P2FlashFix
{
    // Test bot mutation flag: when true, skip material/list isolation so the
    // flash test can verify it detects shared materials.
    internal static bool TestOff;

    private static float _nextCheck;
    private static int _isolatedCount;

    internal static void Reset()
    {
        _nextCheck = 0f;
        _isolatedCount = 0;
    }

    internal static void Isolate(PlayerCharacter p1, PlayerCharacter p2)
    {
        if (TestOff || p1 == null || p2 == null)
            return;
        try
        {
            var rewired = RewireBodySpriteList(p1, p2);
            var cloned = CloneSharedMaterials(p1, p2);
            if (rewired > 0 || cloned > 0)
            {
                _isolatedCount += cloned;
                Plugin.Logger.LogInfo($"P2 flash fix: rewired {rewired} body sprite ref(s), isolated {cloned} shared material(s) on player 2");
            }
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"P2 flash fix: {exception.Message}");
        }
    }

    internal static void Tick(PlayerCharacter p1, PlayerCharacter p2)
    {
        if (TestOff || p1 == null || p2 == null)
            return;
        if (Time.realtimeSinceStartup < _nextCheck)
            return;
        _nextCheck = Time.realtimeSinceStartup + 1.5f;
        Isolate(p1, p2);
    }

    private static int RewireBodySpriteList(PlayerCharacter p1, PlayerCharacter p2)
    {
        var list = p2.m_CharacterBodySprites;
        if (list == null)
            return 0;
        var p1Root = p1.transform;
        var p2Root = p2.transform;
        var fixedCount = 0;
        for (var i = 0; i < list.Count; i++)
        {
            var sr = list[i];
            if (sr == null || !sr.transform.IsChildOf(p1Root))
                continue;
            var path = RelativePath(p1Root, sr.transform);
            var target = path.Length == 0 ? p2Root : p2Root.Find(path);
            var match = target != null ? target.GetComponent<SpriteRenderer>() : null;
            list[i] = match;
            fixedCount++;
        }
        return fixedCount;
    }

    private static int CloneSharedMaterials(PlayerCharacter p1, PlayerCharacter p2)
    {
        var p1Mats = new HashSet<Material>();
        foreach (var sr in p1.GetComponentsInChildren<SpriteRenderer>(true))
        {
            if (sr != null && sr.sharedMaterial != null)
                p1Mats.Add(sr.sharedMaterial);
        }
        var cloned = 0;
        var map = new Dictionary<Material, Material>();
        foreach (var sr in p2.GetComponentsInChildren<SpriteRenderer>(true))
        {
            if (sr == null)
                continue;
            var mat = sr.sharedMaterial;
            if (mat == null || !p1Mats.Contains(mat))
                continue;
            if (!map.TryGetValue(mat, out var copy))
            {
                copy = new Material(mat) { name = mat.name + " (P2)" };
                map[mat] = copy;
            }
            sr.sharedMaterial = copy;
            cloned++;
        }
        return cloned;
    }

    // Diagnostic helper for automated tests: count any SpriteRenderer on P2
    // sharing a Material instance with P1, or any P2 m_CharacterBodySprites
    // entry still inside P1.
    internal static (int sharedMaterials, int p1BodyRefs) Audit(PlayerCharacter p1, PlayerCharacter p2)
    {
        if (p1 == null || p2 == null)
            return (0, 0);
        var p1Mats = new HashSet<Material>();
        foreach (var sr in p1.GetComponentsInChildren<SpriteRenderer>(true))
            if (sr != null && sr.sharedMaterial != null)
                p1Mats.Add(sr.sharedMaterial);
        var shared = 0;
        foreach (var sr in p2.GetComponentsInChildren<SpriteRenderer>(true))
            if (sr != null && sr.sharedMaterial != null && p1Mats.Contains(sr.sharedMaterial))
                shared++;
        var p1Refs = 0;
        if (p2.m_CharacterBodySprites != null)
            foreach (var sr in p2.m_CharacterBodySprites)
                if (sr != null && sr.transform.IsChildOf(p1.transform))
                    p1Refs++;
        return (shared, p1Refs);
    }

    private static string RelativePath(Transform root, Transform child)
    {
        var parts = new List<string>();
        for (var t = child; t != null && t != root; t = t.parent)
            parts.Insert(0, t.name);
        return string.Join("/", parts);
    }
}

// AniClipEvents.DoDamageEvent.Fire applies bite damage to hasTarget.Target
// (which can be P2), then calls base.player.OnBiteHit() (which always uses
// InGameManager.Instance.playerCharacter, i.e. P1). Run Fire during P2's turn
// whenever the creature's target is P2 so P1 never flashes/bleeds for P2's hit.
[HarmonyPatch(typeof(AniClipEvents.DoDamageEvent), nameof(AniClipEvents.DoDamageEvent.Fire))]
internal static class DoDamageEventRedirect
{
    private struct State
    {
        public bool SwappedTurn;
        public DR.AI.SABaseFishSystem Fish;
        public Transform PrevTarget;
    }

    private static void Prefix(AniClipEvents.DoDamageEvent __instance, Animator __0, ref State __state)
    {
        __state = default;
        var p1 = SecondDiver.Player1;
        var p2 = SecondDiver.Player2;
        if (p2 == null || P2FlashFix.TestOff || SecondDiver.InPlayer2Turn)
            return;
        try
        {
            // If this creature is holding Player 1 (e.g. P2 shot the shark to rescue P1,
            // switching shark.Target to P2), keep both direct and DOT damage on P1!
            var holdingP1 = (__0 != null && NoSharkGrab.IsHoldingP1(__0))
                || (p1 != null && (p1.IsBattleQTEState || GrabAttach.P1Attached)
                    && !P2Grab.HoldsBy(__0) && !QteRedirect.Targets(__0));
            if (holdingP1)
            {
                var fish = __instance?.saAI;
                if (fish != null && p1 != null && fish.Target != null && GrabRedirect.TargetsPlayer2(fish.Target))
                {
                    __state.Fish = fish;
                    __state.PrevTarget = fish.Target;
                    fish.Target = p1.transform;
                }
                return;
            }

            var onP2 = false;
            var target = __instance?.hasTarget?.Target;
            if (target != null && GrabRedirect.TargetsPlayer2(target))
                onP2 = true;
            else if (__0 != null && (P2Grab.HoldsBy(__0) || QteRedirect.Targets(__0)))
                onP2 = true;
            if (!onP2)
                return;
            SecondDiver.BeginPlayer2Turn(p2);
            __state.SwappedTurn = true;
        }
        catch
        {
        }
    }

    private static void Postfix(State __state)
    {
        if (__state.SwappedTurn && SecondDiver.Player2 != null)
            SecondDiver.EndPlayer2Turn(SecondDiver.Player2);
        if (__state.Fish != null && __state.PrevTarget != null)
        {
            try { __state.Fish.Target = __state.PrevTarget; } catch { }
        }
    }
}
