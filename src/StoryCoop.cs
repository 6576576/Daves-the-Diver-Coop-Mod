using System;
using UnityEngine;
using UnityEngine.Playables;
using Object = UnityEngine.Object;

namespace DaveTheDiverCoop;

// Problem: During story scenes, dialogues, and Timeline cutscenes:
//  - CoopCamera / CameraGuard fought cutscene camera pans and zooms.
//  - Player 2 kept draining oxygen, taking damage, or moving freely during
//    cutscenes and could get left far behind if a cutscene teleported Player 1.
//
// Fix:
//  - Detect active story playback via ScenarioManager.IsPlaying,
//    DialogueManager.IsPlaying, PlayerCharacter.IsScenarioPlaying, BossCoop.InBossCutscene,
//    or any active PlayableDirector (non-looping cutscene timeline).
//  - While a story scene is playing:
//    * Yield CoopCamera & CameraGuard to the game's cutscene camera.
//    * Keep Player 2 invincible and pause Player 2's oxygen drain so P2 never
//      dies during a long dialogue/cutscene.
//    * Suppress P2 combat inputs during story cutscenes (while keeping P2
//      visible beside P1).
//  - When the story scene finishes:
//    * Restore P2's invincibility & oxygen drain.
//    * If the cutscene moved P1 far from P2 (> 8 m), bring P2 neatly beside P1.
internal static class StoryCoop
{
    private static bool _inStory;
    private static bool _p2Protected;
    private static float _p2SavedO2;
    private static float _nextDirectorScan;
    private static bool _directorPlaying;

    internal static bool InStory => _inStory;

    private static bool DetectStory()
    {
        try
        {
            if (Singleton<ScenarioManager>.hasInstance && Singleton<ScenarioManager>.Instance.IsPlaying)
                return true;
            if (Singleton<DialogueManager>.hasInstance && Singleton<DialogueManager>.Instance.IsPlaying)
                return true;
            var p1 = SecondDiver.Player1;
            if (p1 != null && p1.IsScenarioPlaying)
                return true;
            if (BossCoop.InBossCutscene)
                return true;
            if (Time.realtimeSinceStartup >= _nextDirectorScan)
            {
                _nextDirectorScan = Time.realtimeSinceStartup + 0.35f;
                _directorPlaying = false;
                foreach (var d in Object.FindObjectsByType<PlayableDirector>(FindObjectsSortMode.None))
                {
                    if (d != null && d.isActiveAndEnabled && d.state == PlayState.Playing &&
                        d.extrapolationMode != DirectorWrapMode.Loop && d.duration > 0.5)
                    {
                        _directorPlaying = true;
                        break;
                    }
                }
            }
            if (_directorPlaying)
                return true;
        }
        catch { }
        return false;
    }

    internal static void Tick()
    {
        var now = DetectStory();
        if (now != _inStory)
        {
            _inStory = now;
            if (now)
                OnStoryStart();
            else
                OnStoryEnd();
        }
        if (!_inStory)
            return;

        // While a story/dialogue scene runs, preserve P2's oxygen so P2 cannot
        // suffocate during cutscenes.
        var p2 = SecondDiver.Player2;
        if (p2 != null && p2.BreathHandler != null)
        {
            if (!_p2Protected)
                ProtectP2(p2);
            if (_p2SavedO2 > 0f && p2.BreathHandler.HP < _p2SavedO2)
                p2.BreathHandler.HP = _p2SavedO2;
        }
    }

    private static void OnStoryStart()
    {
        Plugin.Logger.LogInfo("Story co-op: story/cutscene started — yielding camera and protecting Player 2");
        var p2 = SecondDiver.Player2;
        if (p2 != null)
            ProtectP2(p2);
    }

    private static void ProtectP2(PlayerCharacter p2)
    {
        _p2Protected = true;
        try
        {
            _p2SavedO2 = p2.BreathHandler != null ? p2.BreathHandler.HP : 0f;
            p2.SetInvincible(InvincibleCallerType.Scenario, true);
        }
        catch { }
    }

    private static void OnStoryEnd()
    {
        Plugin.Logger.LogInfo("Story co-op: story/cutscene finished — restoring Player 2 and co-op camera");
        var p1 = SecondDiver.Player1;
        var p2 = SecondDiver.Player2;
        if (p2 != null && _p2Protected)
        {
            try { p2.SetInvincible(InvincibleCallerType.Scenario, false); } catch { }
            // If the cutscene teleported P1 to a new area, bring P2 alongside P1.
            if (p1 != null && Vector2.Distance(p1.transform.position, p2.transform.position) > 8f)
            {
                var pos = p1.transform.position + new Vector3(-1.5f, 0f, 0f);
                p2.transform.position = pos;
                var rb = p2.GetComponent<Rigidbody2D>();
                if (rb != null)
                {
                    rb.position = pos;
                    rb.velocity = Vector2.zero;
                }
                Plugin.Logger.LogInfo($"Story co-op: brought Player 2 back beside Player 1 at {pos}");
            }
        }
        _p2Protected = false;
        _p2SavedO2 = 0f;
    }
}
