using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using DR.AI;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace DaveTheDiverCoop;

// Player 2 Harpoon / Gun Aiming Focus Compromise.
//
// In single-player, holding aim activates FocusLayer (global Time.timeScale slow-mo +
// full-screen darkening vignette). In local co-op, letting Player 2 trigger global
// slow-mo or darken the shared screen disrupts Player 1 (and P2's cloned PlayerCharacter
// also starts with PlayerFocusLayer == null, causing NRE in PlayerRangeAttackStartSMB).
//
// Solution:
//  - Default ("LocalBubble"): localized bullet-time bubble around P2's aim zone that
//    slows nearby live fish movement (BuffDataContainer) and animation (AniSpeedManager)
//    without touching global Time.timeScale or darkening P1's screen, plus subtle
//    aim-cone magnetism and a translucent world-projected focus ring indicator.
//  - "GlobalWhenP1Idle": permits native FocusLayer when P1 is idle, falling back to
//    LocalBubble whenever P1 is active (aiming, melee, QTE, dash, grabbing, locked).
//  - "Off": disables P2 slowdown/assist while keeping FocusLayer NRE & P1-cancel guards.
internal static class P2HarpoonFocus
{
    internal enum FocusMode
    {
        LocalBubble,
        GlobalWhenP1Idle,
        Off
    }

    private struct SlowedEntry
    {
        public FishAISystem Fish;
        public BuffDataContainer Buff;
        public Animator Anim;
        public float LastScale;
    }

    private const int P2FocusSpeedTid = -99201;
    private const int P1FocusSpeedTid = -99202;
    private const string P2FocusAnimKey = "P2Focus";
    private const string P1FocusAnimKey = "P1Focus";
    private const float RampInDuration = 0.18f;
    private const float FishScanInterval = 0.25f;
    private const float P1ProtectRadius = 1.8f;
    private const float P2OverrideRadius = 2.5f;
    private const float P2ProtectRadius = 1.8f;
    private const float P1OverrideRadius = 3.0f;
    private const float AimAssistConeDeg = 12f;
    private const float HarpoonAssistRange = 6.0f;
    private const float GunAssistRange = 10.0f;

    // Mutation-test toggles.
    internal static bool TestOff;
    internal static bool P1FocusTestOff;

    // True while P1 is inside PlayerRangeAttackSMBExit so FocusLayer.EndFocus allows P1's own exit.
    internal static bool P1ExitingAim;

    private static ConfigEntry<string> _modeConfig;
    private static ConfigEntry<float> _fishTimeScaleConfig;
    private static ConfigEntry<float> _bubbleRadiusConfig;
    private static ConfigEntry<float> _aimAssistStrengthConfig;
    private static ConfigEntry<bool> _showVisualIndicatorConfig;

    // Player 1 bullet-time isolation so aiming as P1 never slows down P2.
    private static ConfigEntry<bool> _p1IsolateConfig;
    private static ConfigEntry<float> _p1FishTimeScaleConfig;
    private static ConfigEntry<float> _p1BubbleRadiusConfig;

    private static readonly Dictionary<IntPtr, SlowedEntry> _slowed = new();
    private static readonly Dictionary<IntPtr, SlowedEntry> _p1Slowed = new();
    private static readonly HashSet<IntPtr> _keepThisTick = new();
    private static readonly List<IntPtr> _toRemove = new();

    private static FishAISystem[] _cachedFish;
    private static float _nextFishScan;
    private static string _lastScene = string.Empty;
    private static bool _loggedFocusLayerFix;
    private static bool _active;
    private static bool _p1Active;
    private static bool _p2UsingGlobalFocus;
    private static bool _forceLocalBubbleForTest;
    private static float _focusAlpha;
    private static float _p1FocusAlpha;
    private static Vector3 _bubbleCenter;
    private static float _lastEffectiveScale = 1f;

    private static Texture2D _ringTex;
    private static GUIStyle _badgeStyle;

    internal static FocusMode Mode
    {
        get
        {
            if (_forceLocalBubbleForTest)
                return FocusMode.LocalBubble;
            var raw = _modeConfig?.Value?.Trim();
            if (string.Equals(raw, "GlobalWhenP1Idle", StringComparison.OrdinalIgnoreCase))
                return FocusMode.GlobalWhenP1Idle;
            if (string.Equals(raw, "Off", StringComparison.OrdinalIgnoreCase))
                return FocusMode.Off;
            return FocusMode.LocalBubble;
        }
    }

    internal static float FishTimeScale => Mathf.Clamp(_fishTimeScaleConfig?.Value ?? 0.40f, 0.15f, 1.0f);
    internal static float BubbleRadius => Mathf.Clamp(_bubbleRadiusConfig?.Value ?? 5.5f, 2.0f, 12.0f);
    internal static float AimAssistStrength => Mathf.Clamp(_aimAssistStrengthConfig?.Value ?? 0.35f, 0f, 0.75f);
    internal static bool ShowVisualIndicator => _showVisualIndicatorConfig?.Value ?? true;

    internal static bool Active => _active;
    internal static int TrackedCount => _slowed.Count;
    internal static bool IsP2UsingGlobalFocus => _p2UsingGlobalFocus;
    internal static bool IsolateP1BulletTime => !P1FocusTestOff && (_p1IsolateConfig?.Value ?? true);
    internal static float P1FishTimeScale => Mathf.Clamp(_p1FishTimeScaleConfig?.Value ?? 0.25f, 0.15f, 1.0f);
    internal static float P1BubbleRadius => Mathf.Clamp(_p1BubbleRadiusConfig?.Value ?? 14.0f, 4.0f, 24.0f);

    internal static void Bind(ConfigFile config)
    {
        _modeConfig = config.Bind(
            "Player2Focus",
            "Mode",
            "LocalBubble",
            "Player 2 aiming focus mode: LocalBubble (slows fish in P2's aim zone without touching global time or P1's screen), " +
            "GlobalWhenP1Idle (uses native global slow-mo only when P1 is idle, otherwise LocalBubble), or Off.");
        _fishTimeScaleConfig = config.Bind(
            "Player2Focus",
            "FishTimeScale",
            0.40f,
            "Movement and animation speed multiplier for fish inside Player 2's aim bubble (clamped 0.15..1.0).");
        _bubbleRadiusConfig = config.Bind(
            "Player2Focus",
            "BubbleRadius",
            5.5f,
            "World-unit radius of Player 2's localized slow-mo bubble (clamped 2.0..12.0).");
        _aimAssistStrengthConfig = config.Bind(
            "Player2Focus",
            "AimAssistStrength",
            0.35f,
            "Subtle aim-cone magnetism strength toward live fish within +/-12 degrees while P2 aims (clamped 0.0..0.75).");
        _showVisualIndicatorConfig = config.Bind(
            "Player2Focus",
            "ShowVisualIndicator",
            true,
            "Draw a translucent focus ring and badge around Player 2's aim bubble while active.");

        _p1IsolateConfig = config.Bind(
            "Player1Focus",
            "IsolateBulletTimeFromP2",
            true,
            "While Player 2 is active in the dive, keep global Time.timeScale at 1.0 when P1 aims and slow fish locally around P1 instead, so P2 never enters bullet time.");
        _p1FishTimeScaleConfig = config.Bind(
            "Player1Focus",
            "FishTimeScale",
            0.25f,
            "Movement and animation speed multiplier for fish inside Player 1's isolated aim bubble (clamped 0.15..1.0).");
        _p1BubbleRadiusConfig = config.Bind(
            "Player1Focus",
            "BubbleRadius",
            14.0f,
            "World-unit radius of Player 1's isolated slow-mo bubble around P1's viewport (clamped 4.0..24.0).");
    }

    internal static void Tick(PlayerCharacter p1, PlayerCharacter p2)
    {
        var scene = SceneManager.GetActiveScene().name;
        if (scene != _lastScene)
        {
            _lastScene = scene;
            _cachedFish = null;
            _nextFishScan = 0f;
            _loggedFocusLayerFix = false;
            P1ExitingAim = false;
            _p2UsingGlobalFocus = false;
            RestoreAll();
            RestoreP1All();
        }

        if (p2 == null || !p2.gameObject.activeInHierarchy)
        {
            _p2UsingGlobalFocus = false;
            if (_slowed.Count > 0 || _active || _focusAlpha > 0f)
                RestoreAll();
            if (_p1Slowed.Count > 0 || _p1Active || _p1FocusAlpha > 0f)
                RestoreP1All();
            return;
        }

        EnsureFocusLayerRef(p1, p2);
        TickP1Focus(p1, p2);

        var fl = ResolveFocusLayer(p1, p2);
        var mode = Mode;

        if (TestOff || mode == FocusMode.Off)
        {
            _p2UsingGlobalFocus = false;
            if (_slowed.Count > 0 || _active || _focusAlpha > 0f)
                RestoreAll();
            GuardStaleFocusLayer(p1, fl);
            return;
        }

        var p2Aiming = IsPlayerAiming(p2);
        if (!p2Aiming)
        {
            _p2UsingGlobalFocus = false;
            if (_slowed.Count > 0 || _active || _focusAlpha > 0f)
                RestoreAll();
            GuardStaleFocusLayer(p1, fl);
            return;
        }

        if (mode == FocusMode.GlobalWhenP1Idle)
        {
            var p1Idle = IsP1Idle(p1);
            if (p1Idle && fl != null && fl.gameObject.activeSelf)
            {
                // Native global FocusLayer is active for P2 while P1 is idle; do not stack local bubble slow.
                _p2UsingGlobalFocus = true;
                if (_slowed.Count > 0 || _active || _focusAlpha > 0f)
                    RestoreAll();
                return;
            }
            if (!p1Idle && _p2UsingGlobalFocus)
            {
                _p2UsingGlobalFocus = false;
                if (fl != null && fl.gameObject.activeSelf && !IsPlayerAiming(p1))
                {
                    try { fl.EndFocus(); } catch { }
                }
            }
        }
        else
        {
            _p2UsingGlobalFocus = false;
            GuardStaleFocusLayer(p1, fl);
        }

        var dt = Time.unscaledDeltaTime;
        if (dt <= 0f)
            dt = 0.016f;
        _focusAlpha = Mathf.MoveTowards(_focusAlpha, 1f, dt / RampInDuration);
        ApplyLocalBubble(p1, p2, forceRescan: false);
    }

    internal static void ForceTickForTest(PlayerCharacter p1, PlayerCharacter p2, bool fullRamp)
    {
        if (p2 == null)
            return;
        EnsureFocusLayerRef(p1, p2);
        if (TestOff || Mode == FocusMode.Off)
        {
            RestoreAll();
            return;
        }
        if (!IsPlayerAiming(p2))
        {
            RestoreAll();
            return;
        }
        if (fullRamp)
            _focusAlpha = 1f;
        else
            _focusAlpha = Mathf.Clamp01(_focusAlpha + 0.5f);
        ApplyLocalBubble(p1, p2, forceRescan: true);
    }

    internal static void RestoreAll()
    {
        if (_slowed.Count > 0)
        {
            foreach (var kv in _slowed)
                RestoreEntry(kv.Value);
            _slowed.Clear();
        }
        _keepThisTick.Clear();
        _toRemove.Clear();
        _focusAlpha = 0f;
        _active = false;
        _lastEffectiveScale = 1f;
    }

    internal static void RestoreP1All()
    {
        if (_p1Slowed.Count > 0)
        {
            foreach (var kv in _p1Slowed)
                RestoreEntry(kv.Value, P1FocusSpeedTid, P1FocusAnimKey);
            _p1Slowed.Clear();
        }
        _p1FocusAlpha = 0f;
        _p1Active = false;
    }

    internal static void OnFishDisabled(FishAISystem fish)
    {
        if (fish == null)
            return;
        var ptr = fish.Ptr();
        if (_slowed.TryGetValue(ptr, out var entry))
        {
            RestoreEntry(entry, P2FocusSpeedTid, P2FocusAnimKey);
            _slowed.Remove(ptr);
        }
        if (_p1Slowed.TryGetValue(ptr, out var p1Entry))
        {
            RestoreEntry(p1Entry, P1FocusSpeedTid, P1FocusAnimKey);
            _p1Slowed.Remove(ptr);
        }
    }

    private static void TickP1Focus(PlayerCharacter p1, PlayerCharacter p2)
    {
        if (!IsolateP1BulletTime || p1 == null || !p1.gameObject.activeInHierarchy)
        {
            if (_p1Slowed.Count > 0 || _p1Active || _p1FocusAlpha > 0f)
                RestoreP1All();
            return;
        }

        if (!IsPlayerAiming(p1))
        {
            if (_p1Slowed.Count > 0 || _p1Active || _p1FocusAlpha > 0f)
                RestoreP1All();
            return;
        }

        // Ensure global FocusLayer TimeScale was not left lowered if P2 joined mid-aim.
        try
        {
            if (SingletonNoMono<TimeManager>.hasInstance && !_p2UsingGlobalFocus)
            {
                var tm = SingletonNoMono<TimeManager>.Instance;
                if (tm?.timeScaleControllers != null &&
                    tm.timeScaleControllers.TryGetValue(TimeScaleController.Type.FocusLayer, out var flCtrl) &&
                    flCtrl != null && flCtrl.scale < 0.999f)
                {
                    tm.SetTimeScale(TimeScaleController.Type.FocusLayer, 1f, null);
                }
            }
        }
        catch { }

        var dt = Time.unscaledDeltaTime;
        if (dt <= 0f) dt = 0.016f;
        _p1FocusAlpha = Mathf.MoveTowards(_p1FocusAlpha, 1f, dt / RampInDuration);
        ApplyP1LocalBubble(p1, p2, forceRescan: false);
    }

    private static void ApplyP1LocalBubble(PlayerCharacter p1, PlayerCharacter p2, bool forceRescan)
    {
        var radius = P1BubbleRadius;
        var p1Pos = p1.transform.position;
        var p1Pos2D = new Vector2(p1Pos.x, p1Pos.y);
        var aimDir = p1.aimInput.sqrMagnitude > 0.01f
            ? p1.aimInput.normalized
            : (p1.transform.lossyScale.x < 0f ? Vector2.left : Vector2.right);
        var centerOffset = Mathf.Min(2.5f, radius * 0.25f);
        var bubbleCenter2D = p1Pos2D + aimDir * centerOffset;
        var effectiveScale = Mathf.Lerp(1f, P1FishTimeScale, _p1FocusAlpha);
        _p1Active = true;

        var hasP2 = p2 != null;
        var p2Pos2D = hasP2 ? new Vector2(p2.transform.position.x, p2.transform.position.y) : Vector2.zero;
        var radiusSqr = radius * radius;

        _keepThisTick.Clear();
        var fishes = GetActiveFish(forceRescan);
        if (fishes != null)
        {
            for (var i = 0; i < fishes.Length; i++)
            {
                var fish = fishes[i];
                if (!IsEligibleFish(fish))
                    continue;
                var fishPos2D = FishWorldCenter(fish);
                if ((fishPos2D - bubbleCenter2D).sqrMagnitude > radiusSqr)
                    continue;
                // Protect fish right next to P2 when P1 is farther away.
                if (hasP2
                    && Vector2.Distance(fishPos2D, p2Pos2D) < P2ProtectRadius
                    && Vector2.Distance(fishPos2D, p1Pos2D) > P1OverrideRadius)
                    continue;

                var buff = fish.GetBuffComponents();
                var anim = fish.FishAnimator != null ? fish.FishAnimator.FishAnimator : null;
                if (buff == null && anim == null)
                    continue;

                var ptr = fish.Ptr();
                _keepThisTick.Add(ptr);

                var needsUpdate = true;
                if (_p1Slowed.TryGetValue(ptr, out var existing))
                {
                    var scaleChanged = Mathf.Abs(existing.LastScale - effectiveScale) > 0.002f;
                    var animCleared = anim != null && !anim.HasSpeed(P1FocusAnimKey);
                    needsUpdate = scaleChanged || animCleared;
                }

                if (needsUpdate)
                {
                    try { buff?.AddMoveSpeedParam(P1FocusSpeedTid, effectiveScale); } catch { }
                    try { if (anim != null) anim.SetSpeed(effectiveScale, P1FocusAnimKey); } catch { }
                    _p1Slowed[ptr] = new SlowedEntry
                    {
                        Fish = fish,
                        Buff = buff,
                        Anim = anim,
                        LastScale = effectiveScale
                    };
                }
            }
        }

        if (_p1Slowed.Count > 0)
        {
            _toRemove.Clear();
            foreach (var kv in _p1Slowed)
            {
                if (!_keepThisTick.Contains(kv.Key) || kv.Value.Fish == null)
                    _toRemove.Add(kv.Key);
            }
            for (var i = 0; i < _toRemove.Count; i++)
            {
                var key = _toRemove[i];
                if (_p1Slowed.TryGetValue(key, out var entry))
                {
                    RestoreEntry(entry, P1FocusSpeedTid, P1FocusAnimKey);
                    _p1Slowed.Remove(key);
                }
            }
        }
    }

    internal static void RunP1BulletTimeIsolationTest(Action<bool, string, string> result)
    {
        var p1 = SecondDiver.Player1;
        var p2 = SecondDiver.Player2;
        if (p1 == null || p2 == null)
        {
            result(false, "P1 bullet-time isolation", "P1 or P2 missing");
            return;
        }

        var prevP1State = p1.GetRangeActionState;
        var prevIsolate = _p1IsolateConfig?.Value ?? true;
        var prevMut = P1FocusTestOff;
        GameObject spawnedGo = null;
        FishAISystem testFish = null;
        var movedExisting = false;
        var origFishPos = Vector3.zero;
        try
        {
            if (_p1IsolateConfig != null) _p1IsolateConfig.Value = true;
            P1FocusTestOff = false;
            RestoreP1All();

            var spawnPos = p1.transform.position + Vector3.right * 3.0f;
            try { spawnedGo = FishSpawner.SpawnAt("Saw", spawnPos); } catch { }
            if (spawnedGo != null)
            {
                var cand = spawnedGo.GetComponentInChildren<FishAISystem>(true);
                if (cand != null && IsEligibleFish(cand) && cand.GetBuffComponents() != null)
                {
                    testFish = cand;
                    MoveFishForTest(testFish, spawnPos);
                }
                else
                {
                    Object.Destroy(spawnedGo);
                    spawnedGo = null;
                }
            }
            if (testFish == null)
            {
                var all = Object.FindObjectsByType<FishAISystem>(FindObjectsSortMode.None);
                foreach (var f in all)
                {
                    if (!IsEligibleFish(f) || f.GetBuffComponents() == null) continue;
                    testFish = f;
                    movedExisting = true;
                    origFishPos = f.transform.position;
                    MoveFishForTest(testFish, spawnPos);
                    break;
                }
            }

            var buff = testFish?.GetBuffComponents();
            var moveBefore = buff != null ? buff.MoveSpeedParameter : 1f;

            // Simulate P1 entering aim & FocusLayer attempting to slow global Time.timeScale to 0.2f.
            p1.SetRangeActionState(RangeActionState.Aim);
            SingletonNoMono<TimeManager>.Instance.SetTimeScale(TimeScaleController.Type.FocusLayer, 0.2f, null);
            _p1FocusAlpha = 1f;
            ApplyP1LocalBubble(p1, p2, forceRescan: true);

            var tsDuring = Time.timeScale;
            var moveDuring = buff != null ? buff.MoveSpeedParameter : 1f;
            var p1Tracked = _p1Slowed.Count;

            // End P1 aim -> fish restores.
            p1.SetRangeActionState(RangeActionState.None);
            RestoreP1All();
            var moveAfter = buff != null ? buff.MoveSpeedParameter : 1f;

            var ok = Mathf.Abs(tsDuring - 1f) < 0.01f
                && (testFish == null || (moveDuring / Mathf.Max(0.05f, moveBefore) < 0.5f && moveAfter / Mathf.Max(0.05f, moveBefore) >= 0.99f && p1Tracked >= 1));
            result(ok, "P1 bullet-time isolation",
                $"timeScale={tsDuring:F2} (P2 unaffected), p1FishMove={moveDuring:F2}->{moveAfter:F2}, p1Tracked={p1Tracked}");

            // Mutation check: with P1FocusTestOff = true, SetTimeScale(FocusLayer, 0.25f) MUST drop Time.timeScale.
            P1FocusTestOff = true;
            SingletonNoMono<TimeManager>.Instance.SetTimeScale(TimeScaleController.Type.FocusLayer, 0.25f, null);
            var tsMut = Time.timeScale;
            SingletonNoMono<TimeManager>.Instance.SetTimeScale(TimeScaleController.Type.FocusLayer, 1f, null);
            var caught = tsMut < 0.5f;
            result(caught, "P1 bullet-time isolation mutation",
                caught
                    ? $"mutation caught: with isolation off, Time.timeScale dropped to {tsMut:F2}"
                    : $"WARNING: mutation not detected (Time.timeScale={tsMut:F2})");
        }
        catch (Exception e)
        {
            result(false, "P1 bullet-time isolation", $"exception: {e.Message}");
        }
        finally
        {
            P1FocusTestOff = prevMut;
            if (_p1IsolateConfig != null) _p1IsolateConfig.Value = prevIsolate;
            try { SingletonNoMono<TimeManager>.Instance.SetTimeScale(TimeScaleController.Type.FocusLayer, 1f, null); } catch { }
            try { p1.SetRangeActionState(prevP1State); } catch { }
            RestoreP1All();
            if (spawnedGo != null) { try { Object.Destroy(spawnedGo); } catch { } }
            else if (movedExisting && testFish != null) { try { MoveFishForTest(testFish, origFishPos); } catch { } }
        }
    }

    internal static Vector2 ApplyAimAssist(PlayerCharacter p2, Vector2 rawAim)
    {
        if (TestOff || p2 == null || Mode == FocusMode.Off)
            return rawAim;
        var strength = AimAssistStrength;
        if (strength <= 0f || rawAim.sqrMagnitude < 0.01f)
            return rawAim;

        RangeActionType actionType;
        try
        {
            if (p2.GetRangeActionState != RangeActionState.Aim)
                return rawAim;
            actionType = p2.PlayerActionState;
        }
        catch
        {
            return rawAim;
        }

        if (actionType != RangeActionType.Harpoon && actionType != RangeActionType.Gun)
            return rawAim;

        var maxRange = actionType == RangeActionType.Harpoon ? HarpoonAssistRange : GunAssistRange;
        var aimDir = rawAim.normalized;
        var origin = p2.RangeAttackArm != null
            ? (Vector2)p2.RangeAttackArm.transform.position
            : (Vector2)p2.transform.position;

        var fishes = GetActiveFish(forceRescan: false);
        if (fishes == null || fishes.Length == 0)
            return rawAim;

        var bestScore = float.MaxValue;
        var bestDir = Vector2.zero;
        var found = false;

        for (var i = 0; i < fishes.Length; i++)
        {
            var fish = fishes[i];
            if (!IsEligibleFish(fish))
                continue;
            var targetPos = FishWorldCenter(fish);
            var delta = targetPos - origin;
            var dist = delta.magnitude;
            if (dist < 0.25f || dist > maxRange)
                continue;
            var toFish = delta / dist;
            var angle = Vector2.Angle(aimDir, toFish);
            if (angle > AimAssistConeDeg)
                continue;
            var score = angle + dist * 0.5f;
            if (score < bestScore)
            {
                bestScore = score;
                bestDir = toFish;
                found = true;
            }
        }

        if (!found)
            return rawAim;

        var nudged = Vector2.Lerp(aimDir, bestDir, strength);
        return nudged.sqrMagnitude > 0.0001f ? nudged.normalized : rawAim;
    }

    internal static void Draw()
    {
        if (TestOff || !ShowVisualIndicator || !_active || _focusAlpha <= 0.05f)
            return;

        Camera cam = null;
        try
        {
            cam = SplitScreenCamera.CameraForPlayer2 ?? Camera.main;
        }
        catch
        {
            cam = Camera.main;
        }
        if (cam == null)
            return;

        var sp = cam.WorldToScreenPoint(_bubbleCenter);
        if (sp.z <= 0f)
            return;

        var viewRect = cam.pixelRect;
        if (!viewRect.Contains(new Vector2(sp.x, sp.y)))
            return;

        var edge = cam.WorldToScreenPoint(_bubbleCenter + cam.transform.right * BubbleRadius);
        var pxRadius = Mathf.Clamp(Mathf.Abs(edge.x - sp.x), 36f, Mathf.Min(viewRect.width, viewRect.height) * 0.45f);
        var guiX = sp.x;
        var guiY = Screen.height - sp.y;

        EnsureGuiAssets();

        var prevColor = GUI.color;
        try
        {
            // Translucent focus bubble ring
            GUI.color = new Color(0.75f, 0.62f, 1f, 0.42f * _focusAlpha);
            var ringRect = new Rect(guiX - pxRadius, guiY - pxRadius, pxRadius * 2f, pxRadius * 2f);
            GUI.DrawTexture(ringRect, _ringTex);

            // Compact P2 Focus badge just above the ring
            GUI.color = new Color(1f, 1f, 1f, 0.92f * _focusAlpha);
            var labelText = _slowed.Count > 0
                ? $"<color=#C79BFF><b>P2 FOCUS</b></color> {_lastEffectiveScale:0.0}x ({_slowed.Count})"
                : "<color=#C79BFF><b>P2 FOCUS</b></color>";
            var content = new GUIContent(labelText);
            var size = _badgeStyle.CalcSize(content);
            var bw = size.x + 10f;
            var bh = size.y + 2f;

            var minGuiX = viewRect.xMin + 6f;
            var maxGuiX = viewRect.xMax - bw - 6f;
            var minGuiY = Screen.height - viewRect.yMax + 6f;
            var maxGuiY = Screen.height - viewRect.yMin - bh - 6f;

            var bx = Mathf.Clamp(guiX - bw * 0.5f, minGuiX, Mathf.Max(minGuiX, maxGuiX));
            var by = Mathf.Clamp(guiY - pxRadius - bh - 4f, minGuiY, Mathf.Max(minGuiY, maxGuiY));
            GUI.Box(new Rect(bx, by, bw, bh), content, _badgeStyle);
        }
        finally
        {
            GUI.color = prevColor;
        }
    }

    internal static void RunAutomatedTest(Action<bool, string, string> result)
    {
        var p1 = SecondDiver.Player1;
        var p2 = SecondDiver.Player2;
        if (p1 == null || p2 == null)
        {
            result(false, "P2 harpoon focus", "P1 or P2 missing");
            return;
        }

        GameObject spawnedGo = null;
        FishAISystem testFish = null;
        var movedExistingFish = false;
        var movedFishOriginalPos = Vector3.zero;

        var prevActionType = RangeActionType.Harpoon;
        var prevRangeState = RangeActionState.None;
        var prevAimInput = Vector2.right;
        try
        {
            prevActionType = p2.PlayerActionState;
            prevRangeState = p2.GetRangeActionState;
            prevAimInput = p2.aimInput;
        }
        catch { }

        _forceLocalBubbleForTest = true;
        try
        {
            RestoreAll();
            EnsureFocusLayerRef(p1, p2);

            // Pick a side that is not inside P1's 1.8m personal protection zone.
            var aimDir = Vector2.right;
            var spawnPos = p2.transform.position + Vector3.right * 2.5f;
            if (Vector2.Distance(spawnPos, p1.transform.position) < 2.2f)
            {
                aimDir = Vector2.left;
                spawnPos = p2.transform.position + Vector3.left * 2.5f;
            }

            try
            {
                spawnedGo = FishSpawner.SpawnAt("Saw", spawnPos);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning($"P2 focus test: FishSpawner.SpawnAt threw: {e.Message}");
            }

            if (spawnedGo != null)
            {
                var candidate = spawnedGo.GetComponentInChildren<FishAISystem>(true);
                if (candidate != null && IsEligibleFish(candidate) && candidate.GetBuffComponents() != null && candidate.FishAnimator?.FishAnimator != null)
                {
                    testFish = candidate;
                    MoveFishForTest(testFish, spawnPos);
                }
                else
                {
                    Object.Destroy(spawnedGo);
                    spawnedGo = null;
                }
            }

            if (testFish == null)
            {
                // Fallback: nearest active eligible FishAISystem moved near P2.
                var all = Object.FindObjectsByType<FishAISystem>(FindObjectsSortMode.None);
                var bestDist = float.MaxValue;
                for (var i = 0; i < all.Length; i++)
                {
                    var f = all[i];
                    if (!IsEligibleFish(f) || f.GetBuffComponents() == null || f.FishAnimator?.FishAnimator == null)
                        continue;
                    var d = Vector2.Distance(f.transform.position, p2.transform.position);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        testFish = f;
                    }
                }
                if (testFish != null)
                {
                    movedExistingFish = true;
                    movedFishOriginalPos = testFish.transform.position;
                    MoveFishForTest(testFish, spawnPos);
                }
            }

            if (testFish == null)
            {
                result(false, "P2 harpoon focus", "could not spawn or locate an active eligible FishAISystem");
                return;
            }

            var buff = testFish.GetBuffComponents();
            var anim = testFish.FishAnimator?.FishAnimator;
            var moveBefore = buff != null ? buff.MoveSpeedParameter : 1f;
            var animBefore = anim != null ? anim.speed : 1f;

            // Force P2 into harpoon aim and run full-ramp focus tick.
            p2.PlayerActionState = RangeActionType.Harpoon;
            p2.aimInput = aimDir;
            p2.aimInputRight = aimDir;
            P2Keys.Fake.Add(P2Keys.Action.Ok);
            p2.OnStartRangeAttack();
            if (p2.GetRangeActionState != RangeActionState.Aim)
                p2.SetRangeActionState(RangeActionState.Aim);

            // Also exercise FocusLayer.StartFocus directly to prove the Harmony patch suppresses global slow-mo/vignette.
            try { p2.PlayerFocusLayer?.StartFocus(); } catch { }

            ForceTickForTest(p1, p2, fullRamp: true);

            var moveDuring = buff != null ? buff.MoveSpeedParameter : 1f;
            var animDuring = anim != null ? anim.speed : 1f;
            var timeScaleDuring = Time.timeScale;
            var focusLayerOff = p1.PlayerFocusLayer == null || !p1.PlayerFocusLayer.gameObject.activeSelf;
            var trackedDuring = TrackedCount;

            var moveDuringNorm = moveBefore > 0.05f ? moveDuring / moveBefore : moveDuring;
            var animDuringNorm = animBefore > 0.05f
                ? animDuring / animBefore
                : (anim != null ? anim.GetSpeedWithDefaultValue(P2FocusAnimKey, 1f) : 1f);

            // Cancel P2 aim and verify full zero-leak restoration.
            P2Keys.Fake.Remove(P2Keys.Action.Ok);
            p2.OnCancelRangeAttack();
            p2.SetRangeActionState(RangeActionState.None);
            RestoreAll();

            var moveAfter = buff != null ? buff.MoveSpeedParameter : 1f;
            var animAfter = anim != null ? anim.speed : 1f;
            var trackedAfter = TrackedCount;

            var moveAfterNorm = moveBefore > 0.05f ? moveAfter / moveBefore : moveAfter;
            var animAfterNorm = animBefore > 0.05f
                ? animAfter / animBefore
                : (anim != null ? anim.GetSpeedWithDefaultValue(P2FocusAnimKey, 1f) : 1f);

            var ok = moveDuringNorm < 0.6f
                && animDuringNorm < 0.6f
                && Mathf.Abs(timeScaleDuring - 1f) < 0.01f
                && focusLayerOff
                && moveAfterNorm >= 0.99f
                && animAfterNorm >= 0.99f
                && trackedAfter == 0;

            result(ok, "P2 harpoon focus",
                $"move={moveDuring:F2}->{moveAfter:F2} (base {moveBefore:F2}), " +
                $"anim={animDuring:F2}->{animAfter:F2} (base {animBefore:F2}), " +
                $"timeScale={timeScaleDuring:F2}, focusLayerOff={focusLayerOff}, tracked={trackedDuring}->{trackedAfter}");

            // Mutation check: with TestOff=true, P2 aim MUST NOT slow fish or track entries.
            TestOff = true;
            P2Keys.Fake.Add(P2Keys.Action.Ok);
            p2.OnStartRangeAttack();
            if (p2.GetRangeActionState != RangeActionState.Aim)
                p2.SetRangeActionState(RangeActionState.Aim);
            ForceTickForTest(p1, p2, fullRamp: true);

            var moveMutated = buff != null ? buff.MoveSpeedParameter : 1f;
            var moveMutatedNorm = moveBefore > 0.05f ? moveMutated / moveBefore : moveMutated;
            var trackedMutated = TrackedCount;
            var caught = moveMutatedNorm >= 0.99f && trackedMutated == 0;

            result(caught, "P2 harpoon focus mutation",
                caught
                    ? $"mutation caught: TestOff kept fish move={moveMutated:F2}, tracked={trackedMutated}"
                    : $"WARNING: mutation was not detected (move={moveMutated:F2}, tracked={trackedMutated})");
        }
        catch (Exception e)
        {
            result(false, "P2 harpoon focus", $"exception: {e.Message}");
        }
        finally
        {
            TestOff = false;
            _forceLocalBubbleForTest = false;
            P2Keys.Fake.Remove(P2Keys.Action.Ok);
            try
            {
                p2.OnCancelRangeAttack();
                p2.SetRangeActionState(prevRangeState);
                p2.PlayerActionState = prevActionType;
                p2.aimInput = prevAimInput;
                p2.aimInputRight = prevAimInput;
            }
            catch { }

            RestoreAll();

            if (spawnedGo != null)
            {
                try { Object.Destroy(spawnedGo); } catch { }
            }
            else if (movedExistingFish && testFish != null)
            {
                try { MoveFishForTest(testFish, movedFishOriginalPos); } catch { }
            }

            _cachedFish = null;
            _nextFishScan = 0f;
        }
    }

    internal static bool IsP1Idle(PlayerCharacter p1)
    {
        if (p1 == null)
            return true;
        try
        {
            if (p1.IsPlayMeleeAttack || p1.IsBattleQTEState || p1.IsActionLock)
                return false;
            if (p1.GetRangeActionState == RangeActionState.Aim)
                return false;
            if (p1.PlayerBoosterState == BoosterState.booster)
                return false;
            if (p1.CurrentSubSMBState == PlayerSubSMBState.ShortDash || p1.CurrentSubSMBState == PlayerSubSMBState.BattleQTE)
                return false;
            if (p1.grabHandler != null && p1.grabHandler.IsGrabbing)
                return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsPlayerAiming(PlayerCharacter p)
    {
        if (p == null)
            return false;
        try
        {
            return p.GetRangeActionState == RangeActionState.Aim;
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyLocalBubble(PlayerCharacter p1, PlayerCharacter p2, bool forceRescan)
    {
        var radius = BubbleRadius;
        var p2Pos = p2.transform.position;
        var p2Pos2D = new Vector2(p2Pos.x, p2Pos.y);
        var aimDir = ResolveP2AimDirection(p2);
        var centerOffset = Mathf.Min(2.2f, radius * 0.4f);
        _bubbleCenter = new Vector3(p2Pos.x + aimDir.x * centerOffset, p2Pos.y + aimDir.y * centerOffset, p2Pos.z);
        var bubbleCenter2D = new Vector2(_bubbleCenter.x, _bubbleCenter.y);

        var rawScale = Mathf.Lerp(1f, FishTimeScale, _focusAlpha);
        var effectiveScale = (Time.timeScale > 0.05f && Time.timeScale < 0.99f)
            ? Mathf.Clamp(rawScale / Time.timeScale, rawScale, 1f)
            : rawScale;
        _lastEffectiveScale = effectiveScale;
        _active = true;

        var hasP1 = p1 != null;
        var p1Pos2D = hasP1 ? new Vector2(p1.transform.position.x, p1.transform.position.y) : Vector2.zero;
        var radiusSqr = radius * radius;

        _keepThisTick.Clear();
        var fishes = GetActiveFish(forceRescan);
        if (fishes != null)
        {
            for (var i = 0; i < fishes.Length; i++)
            {
                var fish = fishes[i];
                if (!IsEligibleFish(fish))
                    continue;

                var fishPos2D = FishWorldCenter(fish);
                if ((fishPos2D - bubbleCenter2D).sqrMagnitude > radiusSqr)
                    continue;

                // Never slow a fish right in P1's face when P2 is farther away.
                if (hasP1
                    && Vector2.Distance(fishPos2D, p1Pos2D) < P1ProtectRadius
                    && Vector2.Distance(fishPos2D, p2Pos2D) > P2OverrideRadius)
                    continue;

                var buff = fish.GetBuffComponents();
                var anim = fish.FishAnimator != null ? fish.FishAnimator.FishAnimator : null;
                if (buff == null && anim == null)
                    continue;

                var ptr = fish.Ptr();
                _keepThisTick.Add(ptr);

                var needsUpdate = true;
                if (_slowed.TryGetValue(ptr, out var existing))
                {
                    var scaleChanged = Mathf.Abs(existing.LastScale - effectiveScale) > 0.002f;
                    var animCleared = anim != null && !anim.HasSpeed(P2FocusAnimKey);
                    needsUpdate = scaleChanged || animCleared;
                }

                if (needsUpdate)
                {
                    try { buff?.AddMoveSpeedParam(P2FocusSpeedTid, effectiveScale); } catch { }
                    try { if (anim != null) anim.SetSpeed(effectiveScale, P2FocusAnimKey); } catch { }
                    _slowed[ptr] = new SlowedEntry
                    {
                        Fish = fish,
                        Buff = buff,
                        Anim = anim,
                        LastScale = effectiveScale
                    };
                }
            }
        }

        if (_slowed.Count > 0)
        {
            _toRemove.Clear();
            foreach (var kv in _slowed)
            {
                if (!_keepThisTick.Contains(kv.Key) || kv.Value.Fish == null)
                    _toRemove.Add(kv.Key);
            }
            for (var i = 0; i < _toRemove.Count; i++)
            {
                var key = _toRemove[i];
                if (_slowed.TryGetValue(key, out var entry))
                {
                    RestoreEntry(entry);
                    _slowed.Remove(key);
                }
            }
        }
    }

    private static void RestoreEntry(SlowedEntry entry) =>
        RestoreEntry(entry, P2FocusSpeedTid, P2FocusAnimKey);

    private static void RestoreEntry(SlowedEntry entry, int speedTid, string animKey)
    {
        try
        {
            entry.Buff?.RemoveMoveSpeedParam(speedTid);
        }
        catch { }

        try
        {
            if (entry.Anim != null)
                entry.Anim.SetSpeed(1f, animKey);
        }
        catch { }
    }

    private static void EnsureFocusLayerRef(PlayerCharacter p1, PlayerCharacter p2)
    {
        if (p2 == null)
            return;
        try
        {
            if (p2.PlayerFocusLayer != null)
                return;
            var source = p1 != null && p1.PlayerFocusLayer != null
                ? p1.PlayerFocusLayer
                : (Singleton<FocusLayer>.hasInstance ? Singleton<FocusLayer>.Instance : null);
            if (source == null)
                return;
            p2.PlayerFocusLayer = source;
            if (!_loggedFocusLayerFix)
            {
                _loggedFocusLayerFix = true;
                Plugin.Logger.LogInfo("P2 focus: assigned PlayerFocusLayer reference from P1 (prevents NRE in PlayerRangeAttackStartSMB)");
            }
        }
        catch (Exception e)
        {
            if (!_loggedFocusLayerFix)
            {
                _loggedFocusLayerFix = true;
                Plugin.Logger.LogWarning($"P2 focus: failed to assign PlayerFocusLayer: {e.Message}");
            }
        }
    }

    private static FocusLayer ResolveFocusLayer(PlayerCharacter p1, PlayerCharacter p2)
    {
        try
        {
            if (p1 != null && p1.PlayerFocusLayer != null)
                return p1.PlayerFocusLayer;
            if (p2 != null && p2.PlayerFocusLayer != null)
                return p2.PlayerFocusLayer;
            if (Singleton<FocusLayer>.hasInstance)
                return Singleton<FocusLayer>.Instance;
        }
        catch { }
        return null;
    }

    private static void GuardStaleFocusLayer(PlayerCharacter p1, FocusLayer fl)
    {
        if (fl == null || p1 == null)
            return;
        try
        {
            if (fl.gameObject.activeSelf && !IsPlayerAiming(p1) && !_p2UsingGlobalFocus)
                fl.EndFocus();
        }
        catch { }
    }

    private static FishAISystem[] GetActiveFish(bool forceRescan)
    {
        var now = Time.realtimeSinceStartup;
        if (forceRescan || _cachedFish == null || now >= _nextFishScan)
        {
            _nextFishScan = now + FishScanInterval;
            try
            {
                _cachedFish = Object.FindObjectsByType<FishAISystem>(FindObjectsSortMode.None);
            }
            catch
            {
                _cachedFish = Array.Empty<FishAISystem>();
            }
        }
        return _cachedFish;
    }

    private static bool IsEligibleFish(FishAISystem fish)
    {
        if (fish == null || !fish.gameObject.activeInHierarchy)
            return false;
        try
        {
            return !fish.IsDead() && !fish.IsCorpse && !fish.IsFishHooked && !fish.IsFishCaptured;
        }
        catch
        {
            return false;
        }
    }

    private static Vector2 FishWorldCenter(FishAISystem fish)
    {
        try
        {
            var col = fish.FishCollider;
            if (col != null && col.enabled && col.gameObject.activeInHierarchy)
            {
                var b = col.bounds;
                if (b.size.sqrMagnitude > 0.0001f)
                    return new Vector2(b.center.x, b.center.y);
            }
        }
        catch { }
        var p = fish.transform.position;
        return new Vector2(p.x, p.y);
    }

    private static Vector2 ResolveP2AimDirection(PlayerCharacter p2)
    {
        try
        {
            if (p2.aimInput.sqrMagnitude > 0.01f)
                return p2.aimInput.normalized;
            if (p2.aimInputRight.sqrMagnitude > 0.01f)
                return p2.aimInputRight.normalized;
        }
        catch { }

        var keyAim = P2Keys.Aim;
        if (keyAim.sqrMagnitude > 0.01f)
            return keyAim.normalized;

        return p2.transform.lossyScale.x < 0f ? Vector2.left : Vector2.right;
    }

    private static void MoveFishForTest(FishAISystem fish, Vector3 targetPos)
    {
        var pos = new Vector3(targetPos.x, targetPos.y, fish.transform.position.z);
        fish.transform.position = pos;
        var rb = fish.GetComponent<Rigidbody2D>();
        if (rb != null)
        {
            rb.position = new Vector2(pos.x, pos.y);
            rb.velocity = Vector2.zero;
        }
        Physics2D.SyncTransforms();
    }

    private static void EnsureGuiAssets()
    {
        if (_ringTex == null)
        {
            const int size = 128;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            var half = (size - 1) * 0.5f;
            var pixels = new Color32[size * size];
            for (var y = 0; y < size; y++)
            {
                var dy = (y - half) / half;
                for (var x = 0; x < size; x++)
                {
                    var dx = (x - half) / half;
                    var r = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = 0f;
                    if (r < 0.98f)
                    {
                        // Soft outer ring + faint interior tint
                        var ring = Mathf.Clamp01(1f - Mathf.Abs(r - 0.91f) / 0.06f);
                        var fill = r < 0.88f ? 0.14f * (1f - r / 0.88f * 0.4f) : 0f;
                        a = Mathf.Max(ring, fill);
                    }
                    pixels[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(Mathf.Clamp01(a) * 255f));
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply(false, true);
            _ringTex = tex;
        }

        _badgeStyle ??= CoopOverlay.DarkBox(12, TextAnchor.MiddleCenter);
    }
}

// Patch 1: Suppress global FocusLayer slow-mo / vignette when P2 starts aiming in LocalBubble or Off mode.
// NOTE: We intentionally patch FocusLayer rather than PlayerRangeAttackStartSMB (generic base SceneLinkedSMB<T>).
[HarmonyPatch(typeof(FocusLayer), nameof(FocusLayer.StartFocus))]
internal static class P2FocusLayerStartPatch
{
    private static bool Prefix()
    {
        if (SecondDiver.Player2 == null)
            return true;

        var p1 = SecondDiver.Player1;
        if (p1 != null && P2HarpoonFocus.IsPlayerAiming(p1) && !SecondDiver.InPlayer2Turn)
            return true;

        if (P2HarpoonFocus.Mode == P2HarpoonFocus.FocusMode.GlobalWhenP1Idle
            && !P2HarpoonFocus.TestOff
            && P2HarpoonFocus.IsP1Idle(p1))
            return true;

        return false;
    }
}

// Patch 2: Prevent P2 ending aim from cancelling P1's active FocusLayer.
[HarmonyPatch(typeof(FocusLayer), nameof(FocusLayer.EndFocus))]
internal static class P2FocusLayerEndPatch
{
    private static bool Prefix()
    {
        var p1 = SecondDiver.Player1;
        if (SecondDiver.Player2 != null
            && p1 != null
            && P2HarpoonFocus.IsPlayerAiming(p1)
            && !P2HarpoonFocus.P1ExitingAim)
            return false;

        return true;
    }
}

// Patch 3: Track P1's own aim exit (so P1 can end FocusLayer) and restore P2's slowed fish on P2 aim exit.
[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.PlayerRangeAttackSMBExit))]
internal static class P2RangeAttackSmbExitPatch
{
    private static void Prefix(PlayerCharacter __instance, ref bool __state)
    {
        __state = false;
        if (__instance == null)
            return;
        var p2 = SecondDiver.Player2;
        if (p2 == null)
            return;
        var ptr = __instance.Ptr();
        if (ptr == p2.Ptr())
            return;
        var p1 = SecondDiver.Player1;
        if (p1 != null && ptr == p1.Ptr())
        {
            P2HarpoonFocus.P1ExitingAim = true;
            __state = true;
        }
    }

    private static void Postfix(PlayerCharacter __instance, bool __state)
    {
        if (__state)
        {
            P2HarpoonFocus.P1ExitingAim = false;
            P2HarpoonFocus.RestoreP1All();
        }

        var p2 = SecondDiver.Player2;
        if (p2 != null && __instance != null && __instance.Ptr() == p2.Ptr())
            P2HarpoonFocus.RestoreAll();
    }
}

// Patch 5: Keep global Time.timeScale at 1.0 when P1 enters FocusLayer aim while
// Player 2 is active in the dive (P1's fish slowdown is handled locally by P1Focus).
[HarmonyPatch(typeof(TimeManager), nameof(TimeManager.SetTimeScale),
    new[] { typeof(TimeScaleController.Type), typeof(float), typeof(object) })]
internal static class P1FocusTimeScaleIsolatePatch
{
    private static bool Prefix(TimeScaleController.Type type, float value)
    {
        if (type != TimeScaleController.Type.FocusLayer || value >= 0.999f)
            return true;
        var p2 = SecondDiver.Player2;
        if (p2 == null || !p2.gameObject.activeInHierarchy)
            return true;
        if (!P2HarpoonFocus.IsolateP1BulletTime || P2HarpoonFocus.IsP2UsingGlobalFocus)
            return true;
        return false;
    }
}

// Patch 6: Clear any stale armed Idle trigger (e.g. left by OnAfterFreeze after
// taking damage while already in Idle) so P2's next aim is never instantly cancelled.
[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.OnStartRangeAttack))]
internal static class P2ResetStaleIdleBeforeAimPatch
{
    private static void Prefix(PlayerCharacter __instance)
    {
        var p2 = SecondDiver.Player2;
        if (p2 != null && __instance != null && __instance.Ptr() == p2.Ptr())
        {
            try { __instance.characterAnimator?.ResetTrigger(MetaData.k_Hash_Idle); }
            catch { }
        }
    }
}

// Patch 4: Immediately restore & untrack any slowed fish when it is disabled, pooled, or destroyed.
[HarmonyPatch(typeof(FishAISystem), "OnDisable")]
internal static class P2FocusFishDisablePatch
{
    private static void Postfix(FishAISystem __instance)
    {
        P2HarpoonFocus.OnFishDisabled(__instance);
    }
}
