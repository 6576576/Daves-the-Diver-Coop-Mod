using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using Common.Culling;
using DRLODJob;
using HarmonyLib;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace DaveTheDiverCoop;

// True split-screen dual cameras for local co-op:
// - Left half: Player 1's native CameraManager main camera (keeps tag "MainCamera" / Camera.main).
// - Right half: Mod-owned P2 camera ("Untagged") tracking Player 2 independently.
// - UI Overlay camera(s) are detached from P1's URP cameraStack and rendered full-screen
//   into a transparent RenderTexture composited via a ScreenSpaceOverlay Canvas so HUD/UI
//   is never squished into P1's left half.
// - World culling (AutoActivatorJob, SphereCullingVolume, ShadowCullingManager), FishAllocator
//   proximity spawning, per-camera fog/horizon, P2 headlight, and world-space UI anchoring
//   are all adapted so both players can explore far apart independently.
internal static class SplitScreenCamera
{
    private struct SavedOverlayCam
    {
        public Camera Camera;
        public CameraRenderType RenderType;
        public CameraClearFlags ClearFlags;
        public Color BackgroundColor;
        public RenderTexture TargetTexture;
        public Rect Rect;
        public float Depth;
    }

    private static ConfigEntry<bool> _enabled;
    private static ConfigEntry<string> _toggleKey;
    private static ConfigEntry<float> _fovScale;
    private static ConfigEntry<int> _dividerWidth;

    internal static bool Enabled => _enabled != null && _enabled.Value && !TestOff;
    internal static bool Active { get; private set; }
    internal static bool TestOff;
    internal static bool ForceYieldForTest;

    internal static Camera CameraForPlayer1 => _p1Cam;
    internal static Camera CameraForPlayer2 => _p2Cam;

    internal static Rect SavedFullRect { get; private set; } = new Rect(0f, 0f, 1f, 1f);
    internal static Rect LeftRect { get; private set; } = new Rect(0f, 0f, 0.5f, 1f);
    internal static Rect RightRect { get; private set; } = new Rect(0.5f, 0f, 0.5f, 1f);

    private static Camera _p1Cam;
    private static GameObject _p2CamGo;
    private static Camera _p2Cam;
    private static Vector3 _p2SmoothPos;
    private static Vector3 _p2Velocity;
    private static bool _p2HasPos;
    private static bool _p2SnapNext;

    private static float _p1UnscaledFov = 60f;
    private static float _lastScaledP1Fov = 60f;
    private static float _p1UnscaledOrthoSize = 5f;
    private static float _lastScaledP1OrthoSize = 5f;

    // P2 camera shake state
    private static float _p2ShakeTimer;
    private static float _p2ShakeDuration;
    private static float _p2ShakeIntensity;

    // Detached URP UI overlay compositing
    private static readonly List<SavedOverlayCam> _savedOverlays = new();
    private static readonly HashSet<int> _detachedUiIds = new();
    private static Camera _detachedUiCamera;
    private static RenderTexture _uiRt;
    private static GameObject _uiCompositeGo;
    private static RawImage _uiRawImage;

    // Disabled single-camera culling systems
    private static readonly List<SphereCullingVolume> _disabledSphereCullers = new();
    private static readonly List<ShadowCullingManager> _disabledShadowCullers = new();

    // Cached scene helpers & periodic timers
    private static UpdateHorizon _horizon;
    private static float _nextHorizonSearch;
    private static float _nextFishAllocCheck;
    private static float _nextCullerScan;
    private static float _nextHeadlightCheck;
    private static bool? _p2HeadLightState;
    private static bool _toggleWasDown;
    private static bool _rpSubscribed;
    private static float _p2BaseFov = 60f;
    private static float _p2BaseOrthoSize = 5f;
    private static float _p2BaseZOffset = -10f;
    private static Quaternion _p2BaseRotation = Quaternion.identity;
    private static SpriteRenderer _hidFocusLayerRenderer;
    private static readonly HashSet<GlobalSpeedLinePlayer> _activeSpeedLines = new();
    private static readonly List<SCPE.SpeedLines> _suppressedSpeedLines = new();

    internal static void RegisterSpeedLines(GlobalSpeedLinePlayer player, bool playing)
    {
        if (player == null)
            return;
        if (playing)
            _activeSpeedLines.Add(player);
        else
            _activeSpeedLines.Remove(player);
    }

    internal static void Bind(ConfigFile config)
    {
        _enabled = config.Bind("Camera", "SplitScreen", true,
            "Enable split-screen dual cameras during dives (P1 left half, P2 right half).");
        _toggleKey = config.Bind("Camera", "SplitScreenToggleKey", "F1",
            "Key to toggle between split-screen and shared camera (default F1).");
        _fovScale = config.Bind("Camera", "SplitScreenFovScale", 1.0f,
            "Field-of-view scale factor while split-screen is active (clamped 0.8..1.4).");
        _dividerWidth = config.Bind("Camera", "SplitScreenDividerWidth", 3,
            "Width in pixels of the center divider bar between P1 and P2 views.");
    }

    private static int ResolveToggleVk()
    {
        var keyName = _toggleKey?.Value?.Trim();
        if (!string.IsNullOrEmpty(keyName) &&
            Enum.TryParse(keyName, true, out Key key) &&
            P2Keys.TryVirtualKey(key, out var vk))
            return vk;
        return 0x70; // F1 fallback
    }

    internal static bool IsDetachedUiCamera(Camera cam)
    {
        if (cam == null || _detachedUiIds.Count == 0)
            return false;
        return _detachedUiIds.Contains(cam.GetInstanceID());
    }

    internal static bool IsPlayer2Target(Transform target)
    {
        if (target == null)
            return false;
        var p2 = SecondDiver.Player2;
        return p2 != null && (target.Ptr() == p2.transform.Ptr() || target.IsChildOf(p2.transform));
    }

    private static bool ShouldYield(PlayerCharacter p1, PlayerCharacter p2, out global::CameraManager camMgr)
    {
        camMgr = null;
        if (!Enabled || ForceYieldForTest || p1 == null || p2 == null)
            return true;
        if (!Singleton<global::CameraManager>.hasInstance)
            return true;
        camMgr = Singleton<global::CameraManager>.Instance;
        if (camMgr == null || camMgr.mainCamera == null)
            return true;
        if (StoryCoop.InStory || BossCoop.InBossCutscene || PhotoP2.Open)
            return true;
        if (camMgr.useCutSceneCam)
            return true;
        try
        {
            if (camMgr.m_CinemachineBrain != null && camMgr.IsCinemachineBrainOn &&
                camMgr.m_CinemachineBrain.ActiveVirtualCamera != null)
                return true;
        }
        catch { }
        try
        {
            if (camMgr.IsTimelinePlaying())
                return true;
        }
        catch { }
        return false;
    }

    private static void ComputeSplitRects(Rect full)
    {
        if (full.width <= 0.01f || full.height <= 0.01f)
            full = new Rect(0f, 0f, 1f, 1f);
        SavedFullRect = full;
        LeftRect = new Rect(full.x, full.y, full.width * 0.5f, full.height);
        RightRect = new Rect(full.x + full.width * 0.5f, full.y, full.width * 0.5f, full.height);
    }

    private static Rect CaptureFullRect(Camera p1Cam)
    {
        try
        {
            if (Singleton<CameraResolution>.hasInstance)
            {
                var cr = Singleton<CameraResolution>.Instance;
                if (cr != null && cr.m_UpdatedViewRect &&
                    cr.m_CameraViewRect.width > 0.01f && cr.m_CameraViewRect.height > 0.01f)
                    return cr.m_CameraViewRect;
            }
        }
        catch { }
        var r = p1Cam != null ? p1Cam.rect : new Rect(0f, 0f, 1f, 1f);
        return r.width > 0.01f && r.height > 0.01f ? r : new Rect(0f, 0f, 1f, 1f);
    }

    private static void Activate(PlayerCharacter p1, PlayerCharacter p2, global::CameraManager camMgr)
    {
        var p1Cam = camMgr.mainCamera;
        if (p1Cam == null)
            return;

        _p1Cam = p1Cam;
        ComputeSplitRects(CaptureFullRect(p1Cam));

        _p1UnscaledFov = p1Cam.fieldOfView;
        _lastScaledP1Fov = p1Cam.fieldOfView;
        _p1UnscaledOrthoSize = p1Cam.orthographicSize;
        _lastScaledP1OrthoSize = p1Cam.orthographicSize;
        _p2BaseFov = camMgr.originalFieldOfView > 1f ? camMgr.originalFieldOfView : p1Cam.fieldOfView;
        _p2BaseOrthoSize = p1Cam.orthographicSize;
        _p2BaseZOffset = ComputeZOffset(p1, p1Cam, camMgr);
        _p2BaseRotation = p1Cam.transform.rotation;

        // Create P2 camera (strictly Untagged so Camera.main stays P1).
        if (_p2CamGo != null)
            Object.Destroy(_p2CamGo);
        _p2CamGo = new GameObject("Coop P2 Camera");
        _p2CamGo.tag = "Untagged";
        _p2Cam = _p2CamGo.AddComponent<Camera>();
        CopyCameraSettings(p1Cam, _p2Cam);

        var p1Data = p1Cam.GetUniversalAdditionalCameraData();
        var p2Data = _p2Cam.GetUniversalAdditionalCameraData();
        if (p2Data != null)
        {
            p2Data.renderType = CameraRenderType.Base;
            if (p1Data != null)
            {
                p2Data.renderPostProcessing = p1Data.renderPostProcessing;
                p2Data.antialiasing = p1Data.antialiasing;
                p2Data.volumeLayerMask = p1Data.volumeLayerMask;
                p2Data.requiresDepthOption = p1Data.requiresDepthOption;
                p2Data.requiresColorOption = p1Data.requiresColorOption;
            }
        }

        // Initial placement on P2
        var zOffset = ComputeZOffset(p1, p1Cam, camMgr);
        _p2SmoothPos = new Vector3(p2.transform.position.x, p2.transform.position.y, p2.transform.position.z + zOffset);
        _p2Cam.transform.position = _p2SmoothPos;
        _p2Cam.transform.rotation = p1Cam.transform.rotation;
        _p2Velocity = Vector3.zero;
        _p2HasPos = true;
        _p2SnapNext = false;

        // Hand off cleanly from shared CoopCamera so CameraManager tracks P1 directly.
        if (CoopCamera.Following)
            CoopCamera.Stop(p1);
        try
        {
            var anchor = CoopCamera.AnchorTransform;
            if (camMgr.PrimaryTargetTransform == null ||
                (anchor != null && camMgr.PrimaryTargetTransform.Ptr() == anchor.Ptr()))
            {
                camMgr.ChangeTarget(p1.transform);
            }
        }
        catch { }

        // Detach UI overlay cameras & create full-screen RT compositor.
        SetupUiCompositor();

        // Disable single-camera world/shadow culling volumes so P2's area stays rendered.
        DisableSingleCamCullers();

        // Subscribe per-camera URP callbacks.
        if (!_rpSubscribed)
        {
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
            RenderPipelineManager.endCameraRendering += OnEndCameraRendering;
            _rpSubscribed = true;
        }

        _p1Cam.rect = LeftRect;
        _p2Cam.rect = RightRect;
        _p2HeadLightState = null;
        _nextFishAllocCheck = 0f;
        _nextCullerScan = Time.realtimeSinceStartup + 2f;
        _nextHeadlightCheck = 0f;

        Active = true;
        Plugin.Logger.LogInfo(
            $"Split-screen activated: full={SavedFullRect}, left={LeftRect}, right={RightRect}, " +
            $"detachedUI={_detachedUiCamera?.name ?? "none"} (count={_savedOverlays.Count})");
    }

    private static void CopyCameraSettings(Camera src, Camera dst)
    {
        dst.cullingMask = src.cullingMask;
        dst.clearFlags = src.clearFlags;
        dst.backgroundColor = src.backgroundColor;
        dst.nearClipPlane = src.nearClipPlane;
        dst.farClipPlane = src.farClipPlane;
        dst.orthographic = src.orthographic;
        dst.orthographicSize = src.orthographicSize;
        dst.fieldOfView = src.fieldOfView;
        dst.allowHDR = src.allowHDR;
        dst.allowMSAA = src.allowMSAA;
        dst.depth = src.depth + 0.1f;
    }

    private static void EnsureUiRenderTexture()
    {
        var w = Mathf.Max(1, Screen.width);
        var h = Mathf.Max(1, Screen.height);
        if (_uiRt != null && _uiRt.width == w && _uiRt.height == h)
            return;
        if (_uiRt != null)
        {
            if (_detachedUiCamera != null && _detachedUiCamera.targetTexture == _uiRt)
                _detachedUiCamera.targetTexture = null;
            _uiRt.Release();
            Object.Destroy(_uiRt);
            _uiRt = null;
        }
        _uiRt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32)
        {
            name = "CoopSplitScreenUI_RT",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
        };
        _uiRt.Create();
        if (_detachedUiCamera != null)
            _detachedUiCamera.targetTexture = _uiRt;
        if (_uiRawImage != null)
            _uiRawImage.texture = _uiRt;
    }

    private static void EnsureCompositeCanvas()
    {
        if (_uiCompositeGo != null && _uiRawImage != null)
            return;
        if (_uiCompositeGo != null)
            Object.Destroy(_uiCompositeGo);

        _uiCompositeGo = new GameObject("Coop SplitScreen UI Composite");
        var canvas = _uiCompositeGo.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 100;
        // Intentionally NO GraphicRaycaster so clicks pass straight through to the game's UI.

        var imgGo = new GameObject("UI RawImage");
        imgGo.transform.SetParent(_uiCompositeGo.transform, false);
        var rt = imgGo.AddComponent<RectTransform>();
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = Vector2.zero;
        rt.offsetMax = Vector2.zero;
        _uiRawImage = imgGo.AddComponent<RawImage>();
        _uiRawImage.raycastTarget = false;
        _uiRawImage.color = Color.white;
        _uiRawImage.texture = _uiRt;
    }

    private static void SetupUiCompositor()
    {
        try
        {
            _savedOverlays.Clear();
            _detachedUiIds.Clear();
            _detachedUiCamera = null;

            if (_p1Cam == null)
                return;
            var p1Data = _p1Cam.GetUniversalAdditionalCameraData();
            var toDetach = new List<Camera>();
            if (p1Data != null && p1Data.cameraStack != null)
            {
                for (var i = 0; i < p1Data.cameraStack.Count; i++)
                {
                    var c = p1Data.cameraStack[i];
                    if (c != null && c != _p1Cam && c != _p2Cam && !toDetach.Contains(c))
                        toDetach.Add(c);
                }
            }

            // Fallback: if MainCanvasManager.UICamera wasn't in the stack yet, include it.
            Camera mainUiCam = null;
            if (Singleton<MainCanvasManager>.hasInstance && Singleton<MainCanvasManager>.Instance != null)
                mainUiCam = Singleton<MainCanvasManager>.Instance.UICamera;
            if (mainUiCam != null && mainUiCam != _p1Cam && mainUiCam != _p2Cam && !toDetach.Contains(mainUiCam))
                toDetach.Add(mainUiCam);

            if (toDetach.Count == 0)
                return;

            // Remove all overlay cameras from P1's stack.
            if (p1Data != null && p1Data.cameraStack != null)
            {
                for (var i = 0; i < toDetach.Count; i++)
                    p1Data.cameraStack.Remove(toDetach[i]);
            }

            // Preserve original state for clean restore on Stop().
            for (var i = 0; i < toDetach.Count; i++)
            {
                var c = toDetach[i];
                var uData = c.GetUniversalAdditionalCameraData();
                _savedOverlays.Add(new SavedOverlayCam
                {
                    Camera = c,
                    RenderType = uData != null ? uData.renderType : CameraRenderType.Overlay,
                    ClearFlags = c.clearFlags,
                    BackgroundColor = c.backgroundColor,
                    TargetTexture = c.targetTexture,
                    Rect = c.rect,
                    Depth = c.depth,
                });
                _detachedUiIds.Add(c.GetInstanceID());
            }

            // Pick lowest-depth detached camera (preferring UICamera if tied) as the Base UI camera.
            toDetach.Sort((a, b) => a.depth.CompareTo(b.depth));
            _detachedUiCamera = toDetach[0];

            EnsureUiRenderTexture();
            EnsureCompositeCanvas();

            ConfigureDetachedUiStack(toDetach);
        }
        catch (Exception e)
        {
            Plugin.Logger.LogWarning($"Split-screen UI compositor setup: {e.Message}");
        }
    }

    private static void ConfigureDetachedUiStack(List<Camera> ordered)
    {
        if (_detachedUiCamera == null || _uiRt == null)
            return;
        var baseData = _detachedUiCamera.GetUniversalAdditionalCameraData();
        if (baseData != null)
        {
            baseData.renderType = CameraRenderType.Base;
            baseData.cameraStack?.Clear();
        }
        _detachedUiCamera.clearFlags = CameraClearFlags.SolidColor;
        _detachedUiCamera.backgroundColor = Color.clear;
        _detachedUiCamera.rect = new Rect(0f, 0f, 1f, 1f);
        _detachedUiCamera.targetTexture = _uiRt;
        if (_p1Cam != null)
            _detachedUiCamera.depth = _p1Cam.depth + 0.5f;

        // Any higher-depth overlay cameras (e.g. GlobalUI) stack onto the detached UI Base camera.
        for (var i = 0; i < ordered.Count; i++)
        {
            var c = ordered[i];
            if (c == null || c == _detachedUiCamera)
                continue;
            c.rect = new Rect(0f, 0f, 1f, 1f);
            c.targetTexture = null;
            var uData = c.GetUniversalAdditionalCameraData();
            if (uData != null)
                uData.renderType = CameraRenderType.Overlay;
            baseData?.cameraStack?.Add(c);
        }
    }

    internal static void ReapplyUiCameraDetachment()
    {
        if (!Active || _p1Cam == null)
            return;
        try
        {
            var p1Data = _p1Cam.GetUniversalAdditionalCameraData();
            if (p1Data != null && p1Data.cameraStack != null && p1Data.cameraStack.Count > 0)
            {
                // Newly added overlay cameras (e.g. popup/global UI camera) get captured too.
                for (var i = p1Data.cameraStack.Count - 1; i >= 0; i--)
                {
                    var c = p1Data.cameraStack[i];
                    if (c == null || c == _p1Cam || c == _p2Cam)
                        continue;
                    if (!_detachedUiIds.Contains(c.GetInstanceID()))
                    {
                        var uData = c.GetUniversalAdditionalCameraData();
                        _savedOverlays.Add(new SavedOverlayCam
                        {
                            Camera = c,
                            RenderType = uData != null ? uData.renderType : CameraRenderType.Overlay,
                            ClearFlags = c.clearFlags,
                            BackgroundColor = c.backgroundColor,
                            TargetTexture = c.targetTexture,
                            Rect = c.rect,
                            Depth = c.depth,
                        });
                        _detachedUiIds.Add(c.GetInstanceID());
                    }
                    p1Data.cameraStack.RemoveAt(i);
                }
            }

            if (_savedOverlays.Count > 0)
            {
                var live = new List<Camera>(_savedOverlays.Count);
                for (var i = 0; i < _savedOverlays.Count; i++)
                {
                    if (_savedOverlays[i].Camera != null)
                        live.Add(_savedOverlays[i].Camera);
                }
                if (live.Count > 0)
                {
                    live.Sort((a, b) => a.depth.CompareTo(b.depth));
                    if (_detachedUiCamera == null || !live.Contains(_detachedUiCamera))
                        _detachedUiCamera = live[0];
                    EnsureUiRenderTexture();
                    EnsureCompositeCanvas();
                    ConfigureDetachedUiStack(live);
                }
            }

            _p1Cam.rect = LeftRect;
            if (_p2Cam != null)
                _p2Cam.rect = RightRect;
        }
        catch { }
    }

    private static void RestoreUiCompositor()
    {
        try
        {
            if (_detachedUiCamera != null)
            {
                var baseData = _detachedUiCamera.GetUniversalAdditionalCameraData();
                baseData?.cameraStack?.Clear();
            }

            var p1Data = _p1Cam != null ? _p1Cam.GetUniversalAdditionalCameraData() : null;
            for (var i = 0; i < _savedOverlays.Count; i++)
            {
                var s = _savedOverlays[i];
                if (s.Camera == null)
                    continue;
                s.Camera.targetTexture = s.TargetTexture;
                s.Camera.clearFlags = s.ClearFlags;
                s.Camera.backgroundColor = s.BackgroundColor;
                s.Camera.rect = SavedFullRect;
                s.Camera.depth = s.Depth;
                var uData = s.Camera.GetUniversalAdditionalCameraData();
                if (uData != null)
                    uData.renderType = s.RenderType;
                if (p1Data != null && p1Data.cameraStack != null &&
                    s.RenderType == CameraRenderType.Overlay &&
                    !p1Data.cameraStack.Contains(s.Camera))
                {
                    p1Data.cameraStack.Add(s.Camera);
                }
            }
        }
        catch (Exception e)
        {
            Plugin.Logger.LogWarning($"Split-screen UI compositor restore: {e.Message}");
        }

        _savedOverlays.Clear();
        _detachedUiIds.Clear();
        _detachedUiCamera = null;

        if (_uiCompositeGo != null)
        {
            Object.Destroy(_uiCompositeGo);
            _uiCompositeGo = null;
            _uiRawImage = null;
        }
        if (_uiRt != null)
        {
            _uiRt.Release();
            Object.Destroy(_uiRt);
            _uiRt = null;
        }
    }

    private static void DisableSingleCamCullers()
    {
        try
        {
            var spheres = Object.FindObjectsByType<SphereCullingVolume>(FindObjectsSortMode.None);
            for (var i = 0; i < spheres.Length; i++)
            {
                var scv = spheres[i];
                if (scv == null || !scv.enabled)
                    continue;
                if (scv._hasPendingJob)
                {
                    scv._pendingJob.Complete();
                    scv._hasPendingJob = false;
                }
                scv.enabled = false;
                if (scv._uniqueRenderers != null)
                {
                    for (var j = 0; j < scv._uniqueRenderers.Length; j++)
                    {
                        var r = scv._uniqueRenderers[j];
                        if (r != null)
                            r.forceRenderingOff = false;
                    }
                }
                if (!_disabledSphereCullers.Contains(scv))
                    _disabledSphereCullers.Add(scv);
            }
        }
        catch { }

        try
        {
            var shadows = Object.FindObjectsByType<ShadowCullingManager>(FindObjectsSortMode.None);
            for (var i = 0; i < shadows.Length; i++)
            {
                var scm = shadows[i];
                if (scm == null || !scm.enabled)
                    continue;
                scm.enabled = false; // OnDisable() calls RestoreAll() automatically
                if (!_disabledShadowCullers.Contains(scm))
                    _disabledShadowCullers.Add(scm);
            }
        }
        catch { }
    }

    private static void RestoreSingleCamCullers()
    {
        for (var i = 0; i < _disabledSphereCullers.Count; i++)
        {
            var scv = _disabledSphereCullers[i];
            if (scv == null)
                continue;
            try
            {
                if (scv._uniqueRenderers != null && scv._visibleSphereCount != null &&
                    scv._uniqueRenderers.Length == scv._visibleSphereCount.Length)
                {
                    for (var j = 0; j < scv._uniqueRenderers.Length; j++)
                    {
                        var r = scv._uniqueRenderers[j];
                        if (r != null)
                            r.forceRenderingOff = scv._visibleSphereCount[j] <= 0;
                    }
                }
                if (scv._alwaysOnRenderers != null)
                {
                    for (var j = 0; j < scv._alwaysOnRenderers.Length; j++)
                    {
                        var r = scv._alwaysOnRenderers[j];
                        if (r != null)
                            r.forceRenderingOff = false;
                    }
                }
                scv.enabled = true;
            }
            catch { }
        }
        _disabledSphereCullers.Clear();

        for (var i = 0; i < _disabledShadowCullers.Count; i++)
        {
            var scm = _disabledShadowCullers[i];
            if (scm == null)
                continue;
            try { scm.enabled = true; } catch { }
        }
        _disabledShadowCullers.Clear();
    }

    internal static void OnCameraResolutionUpdated(CameraResolution cr, Camera changeCamera)
    {
        if (!Active)
            return;
        try
        {
            if (cr != null && cr.m_CameraViewRect.width > 0.01f && cr.m_CameraViewRect.height > 0.01f)
                ComputeSplitRects(cr.m_CameraViewRect);
            if (_p1Cam != null)
                _p1Cam.rect = LeftRect;
            if (_p2Cam != null)
                _p2Cam.rect = RightRect;
            if (changeCamera != null && _p1Cam != null && changeCamera == _p1Cam)
                changeCamera.rect = LeftRect;
            ReapplyUiCameraDetachment();
        }
        catch { }
    }

    internal static void Tick(PlayerCharacter p1, PlayerCharacter p2)
    {
        // Poll toggle key (default F1)
        if (_enabled != null)
        {
            var down = P2Keys.IsDown(ResolveToggleVk());
            if (down && !_toggleWasDown)
            {
                _enabled.Value = !_enabled.Value;
                Plugin.Logger.LogInfo($"Split-screen toggled {(_enabled.Value ? "ON" : "OFF")} ({_toggleKey?.Value ?? "F1"})");
            }
            _toggleWasDown = down;
        }

        if (ShouldYield(p1, p2, out var camMgr))
        {
            if (Active)
                Stop();
            return;
        }

        if (!Active || _p1Cam == null || _p1Cam != camMgr.mainCamera || _p2Cam == null)
        {
            if (Active)
                Stop();
            Activate(p1, p2, camMgr);
            if (!Active)
                return;
        }

        // Safety net: never leave P1's CameraManager pulled toward a P2-owned target
        // (e.g. a fish hooked by P2's harpoon, P2's gun laser sight, or a world gimmick near P2).
        if (!StoryCoop.InStory && !BossCoop.InBossCutscene)
        {
            try
            {
                var sec = camMgr.SecondTargetTransform;
                if (sec != null && CameraGuard.IsP2OwnedOrNearP2Only(sec))
                    camMgr.RemoveSecondTarget();
            }
            catch { }
        }

        var now = Time.realtimeSinceStartup;

        // Periodically trigger FishAllocators near P2 (every 0.5s).
        if (now >= _nextFishAllocCheck)
        {
            _nextFishAllocCheck = now + 0.5f;
            TickFishAllocatorsForP2(p2);
        }

        // Periodically catch any late-spawned culling volumes (every 2s).
        if (now >= _nextCullerScan)
        {
            _nextCullerScan = now + 2f;
            DisableSingleCamCullers();
        }

        // Independent headlight state for P2 (every 0.25s).
        if (now >= _nextHeadlightCheck)
        {
            _nextHeadlightCheck = now + 0.25f;
            UpdateP2HeadLight(p2);
        }
    }

    private static void TickFishAllocatorsForP2(PlayerCharacter p2)
    {
        if (p2 == null || !Singleton<InGameManager>.hasInstance)
            return;
        try
        {
            var allocs = Singleton<InGameManager>.Instance.FishAllocators;
            if (allocs == null || allocs.Count == 0)
                return;
            var p2Pos = p2.transform.position;
            for (var i = 0; i < allocs.Count; i++)
            {
                var a = allocs[i];
                if (a == null || a.GetIsInstanced || !a.gameObject.activeInHierarchy || a._spawnManual)
                    continue;
                var maxDist = a.spawnCheckDistance * 0.75f;
                if (maxDist <= 0f)
                    continue;
                var dist = (p2Pos - a.GetCenterPos).magnitude;
                if (dist <= maxDist && (a.spawnCheckMinDistance <= 0f || dist >= a.spawnCheckMinDistance))
                {
                    if (a.spawnCheckMinDistance > 0f)
                        a.spawnCheckMinDistance = 0f;
                    a.Spawn(true);
                }
            }
        }
        catch { }
    }

    private static void UpdateP2HeadLight(PlayerCharacter p2)
    {
        if (p2 == null || !Singleton<GlobalAmbientManager>.hasInstance)
            return;
        try
        {
            var gam = Singleton<GlobalAmbientManager>.Instance;
            if (gam == null)
                return;
            bool wantLight;
            var toggle = SceneHeadLightToggle.GetActiveSceneHeadLight();
            if (toggle != null)
            {
                wantLight = true;
            }
            else if (InGameManager.AppliedDayTimeState == DayTimeState.Evening)
            {
                wantLight = true;
            }
            else
            {
                var y = p2.transform.position.y;
                var disabledArea = false;
                var controllers = gam.m_AmbientControllers;
                if (controllers != null)
                {
                    for (var i = 0; i < controllers.Count; i++)
                    {
                        var c = controllers[i];
                        if (c != null && c.lerpBoundary.startPos >= y && c.lerpBoundary.endPos <= y)
                        {
                            disabledArea = c.disableHeadLightThisArea;
                            break;
                        }
                    }
                }
                wantLight = !disabledArea && y < gam.m_HeadLightLinePos;
            }

            if (p2.bodyRenderer != null && !p2.bodyRenderer.enabled)
                wantLight = false;

            if (_p2HeadLightState != wantLight)
            {
                _p2HeadLightState = wantLight;
                p2.SetHeadLight(wantLight);
            }
        }
        catch { }
    }

    private static float ComputeZOffset(PlayerCharacter p1, Camera p1Cam, global::CameraManager camMgr)
    {
        var z = p1Cam.transform.position.z - p1.transform.position.z;
        if (Mathf.Abs(z) < 0.5f && camMgr != null && Mathf.Abs(camMgr.cameraDistance) >= 0.5f)
            z = camMgr.cameraDistance;
        if (Mathf.Abs(z) < 0.5f)
            z = -10f;
        return z;
    }

    internal static void LateTick(PlayerCharacter p1, PlayerCharacter p2)
    {
        if (ShouldYield(p1, p2, out var camMgr))
        {
            if (Active)
                Stop();
            return;
        }

        if (!Active || _p1Cam == null || _p1Cam != camMgr.mainCamera || _p2Cam == null)
        {
            if (Active)
                Stop();
            Activate(p1, p2, camMgr);
            if (!Active)
                return;
        }

        try
        {
            // Keep viewports locked to split halves & RT sized to Screen.
            if (_p1Cam.rect != LeftRect)
                _p1Cam.rect = LeftRect;
            if (_p2Cam.rect != RightRect)
                _p2Cam.rect = RightRect;
            if (_detachedUiCamera != null)
                EnsureUiRenderTexture();

            // Sync camera clip/mask/clear properties and apply FOV scale cleanly.
            // Keep P2's FOV/ortho independent of P1's dynamic aim / shark-grab zoom!
            var scale = Mathf.Clamp(_fovScale?.Value ?? 1.0f, 0.8f, 1.4f);
            if (_p1Cam.orthographic)
            {
                if (Mathf.Abs(_p1Cam.orthographicSize - _lastScaledP1OrthoSize) > 0.001f)
                    _p1UnscaledOrthoSize = _p1Cam.orthographicSize;
                var scaledSize = Mathf.Clamp(_p1UnscaledOrthoSize * scale, 1f, 100f);
                _p1Cam.orthographicSize = scaledSize;
                _lastScaledP1OrthoSize = scaledSize;
                _p2Cam.orthographic = true;
                _p2Cam.orthographicSize = Mathf.Clamp(_p2BaseOrthoSize * scale, 1f, 100f);
            }
            else
            {
                if (Mathf.Abs(_p1Cam.fieldOfView - _lastScaledP1Fov) > 0.001f)
                    _p1UnscaledFov = _p1Cam.fieldOfView;
                var scaledFov = Mathf.Clamp(_p1UnscaledFov * scale, 10f, 120f);
                _p1Cam.fieldOfView = scaledFov;
                _lastScaledP1Fov = scaledFov;
                _p2Cam.orthographic = false;
                var p2BaseFov = camMgr.originalFieldOfView > 1f ? camMgr.originalFieldOfView : _p2BaseFov;
                _p2Cam.fieldOfView = Mathf.Clamp(p2BaseFov * scale, 10f, 120f);
            }

            _p2Cam.cullingMask = _p1Cam.cullingMask;
            _p2Cam.nearClipPlane = _p1Cam.nearClipPlane;
            _p2Cam.farClipPlane = _p1Cam.farClipPlane;
            _p2Cam.clearFlags = _p1Cam.clearFlags;
            _p2Cam.backgroundColor = _p1Cam.backgroundColor;
            _p2Cam.depth = _p1Cam.depth + 0.1f;

            // Compute P2 target position with baseline Z offset during P1 zoom/grab/aim.
            var p1ZoomedOrGrabbed = camMgr.isZoom || P2HarpoonFocus.IsPlayerAiming(p1) || p1.IsBattleQTEState;
            var zOffset = p1ZoomedOrGrabbed ? _p2BaseZOffset : ComputeZOffset(p1, _p1Cam, camMgr);
            if (!p1ZoomedOrGrabbed)
                _p2BaseZOffset = zOffset;
            var p2Pos = p2.transform.position;
            var target = new Vector3(p2Pos.x, p2Pos.y, p2Pos.z + zOffset);

            if (!camMgr.ignoreBoundary)
            {
                var bounds = camMgr.Boundary;
                if (bounds.size.x > 0.1f && bounds.size.x < 1e20f &&
                    bounds.size.y > 0.1f && bounds.size.y < 1e20f)
                {
                    float halfH;
                    if (_p2Cam.orthographic)
                        halfH = _p2Cam.orthographicSize;
                    else
                        halfH = Mathf.Abs(zOffset) * Mathf.Tan(_p2Cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
                    var halfW = halfH * Mathf.Max(0.1f, _p2Cam.aspect);

                    if (bounds.size.x > halfW * 2f)
                        target.x = Mathf.Clamp(target.x, bounds.min.x + halfW, bounds.max.x - halfW);
                    else
                        target.x = bounds.center.x;

                    if (bounds.size.y > halfH * 2f)
                        target.y = Mathf.Clamp(target.y, bounds.min.y + halfH, bounds.max.y - halfH);
                    else
                        target.y = bounds.center.y;
                }
            }

            var dt = Time.timeScale > 0.001f ? Mathf.Max(Time.unscaledDeltaTime, 0.0001f) : Time.deltaTime;
            if (!_p2HasPos || _p2SnapNext || Vector2.Distance(_p2SmoothPos, target) > 20f)
            {
                _p2SmoothPos = target;
                _p2Velocity = Vector3.zero;
                _p2HasPos = true;
                _p2SnapNext = false;
            }
            else if (dt > 0f)
            {
                _p2SmoothPos = Vector3.SmoothDamp(_p2SmoothPos, target, ref _p2Velocity, 0.12f, Mathf.Infinity, dt);
            }

            // Apply P2 camera shake if active.
            var shakeOffset = Vector3.zero;
            if (_p2ShakeTimer > 0f)
            {
                _p2ShakeTimer = Mathf.Max(0f, _p2ShakeTimer - dt);
                var decay = _p2ShakeDuration > 0.001f ? Mathf.Clamp01(_p2ShakeTimer / _p2ShakeDuration) : 0f;
                shakeOffset = (Vector3)(UnityEngine.Random.insideUnitCircle * (_p2ShakeIntensity * decay));
            }

            _p2Cam.transform.position = _p2SmoothPos + shakeOffset;
            _p2Cam.transform.rotation = _p2BaseRotation;
        }
        catch (Exception e)
        {
            Plugin.Logger.LogWarning($"Split-screen LateTick: {e.Message}");
        }
    }

    internal static void ShakeP2(float duration, float intensity)
    {
        if (duration <= 0f || intensity <= 0f)
            return;
        _p2ShakeDuration = Mathf.Max(_p2ShakeDuration, duration);
        _p2ShakeTimer = Mathf.Max(_p2ShakeTimer, duration);
        _p2ShakeIntensity = Mathf.Max(_p2ShakeIntensity, intensity);
    }

    private static void OnBeginCameraRendering(ScriptableRenderContext context, Camera cam)
    {
        if (!Active || cam == null || (cam != _p1Cam && cam != _p2Cam))
            return;
        try
        {
            var isP2 = cam == _p2Cam;
            if (isP2)
                SuppressP1VisualsForP2Camera();
            else
                RestoreP2CameraSuppressions();

            var diver = isP2 ? SecondDiver.Player2 : SecondDiver.Player1;
            var samplePos = diver != null ? diver.transform.position : cam.transform.position;

            // Per-camera GlobalAmbientManager depth/fog evaluation
            if (Singleton<GlobalAmbientManager>.hasInstance)
            {
                var gam = Singleton<GlobalAmbientManager>.Instance;
                if (gam != null && gam.m_UseGlobalFog && gam.m_FogGradient != null &&
                    gam.m_AmbientControllers != null && gam.m_AmbientControllers.Count > 0)
                {
                    var start = -gam.FistAmbPos;
                    var span = -gam.LastAmbPos - start;
                    if (Mathf.Abs(span) > 0.001f)
                    {
                        var t = Mathf.Clamp01((-samplePos.y - start) / span);
                        if (gam.m_UseMultiFog)
                        {
                            Shader.EnableKeyword("_MULTI_FOG");
                            Shader.SetGlobalColor("_NearFogColor", UberShaderUtility.GammaToLinearSpace(gam.m_FogGradient.Evaluate(t)));
                            if (gam.m_MidFogGradient != null)
                                Shader.SetGlobalColor("_MidFogColor", UberShaderUtility.GammaToLinearSpace(gam.m_MidFogGradient.Evaluate(t)));
                            if (gam.m_FarFogGradient != null)
                                Shader.SetGlobalColor("_FarFogColor", UberShaderUtility.GammaToLinearSpace(gam.m_FarFogGradient.Evaluate(t)));
                            if (gam.m_NearFogStartCurve != null)
                                Shader.SetGlobalFloat("_NearFogStart", gam.m_NearFogStartCurve.Evaluate(t));
                            if (gam.m_NearFogEndCurve != null)
                                Shader.SetGlobalFloat("_NearFogEnd", gam.m_NearFogEndCurve.Evaluate(t));
                            if (gam.m_MidFogStartCurve != null)
                                Shader.SetGlobalFloat("_MidFogStart", gam.m_MidFogStartCurve.Evaluate(t));
                            if (gam.m_FarFogStartCurve != null)
                                Shader.SetGlobalFloat("_FarFogStart", gam.m_FarFogStartCurve.Evaluate(t));
                            if (gam.m_FarFogEndCurve != null)
                                Shader.SetGlobalFloat("_FarFogEnd", gam.m_FarFogEndCurve.Evaluate(t));
                        }
                        else
                        {
                            Shader.DisableKeyword("_MULTI_FOG");
                            RenderSettings.fogColor = gam.m_FogGradient.Evaluate(t);
                        }
                    }
                }
            }

            // Per-camera UpdateHorizon blending horizon
            if (_horizon == null && Time.realtimeSinceStartup >= _nextHorizonSearch)
            {
                _nextHorizonSearch = Time.realtimeSinceStartup + 2f;
                _horizon = Object.FindFirstObjectByType<UpdateHorizon>();
            }
            if (_horizon != null && _horizon._horizonTransform != null && Screen.height > 0)
            {
                var hp = _horizon._horizonTransform.position;
                hp.x = cam.transform.position.x;
                _horizon._horizonTransform.position = hp;
                Shader.SetGlobalFloat("_BlendingHorizon", cam.WorldToScreenPoint(hp).y / (float)Screen.height);
            }
        }
        catch { }
    }

    private static void OnEndCameraRendering(ScriptableRenderContext context, Camera cam)
    {
        if (cam == _p2Cam)
            RestoreP2CameraSuppressions();
    }

    private static void SuppressP1VisualsForP2Camera()
    {
        // 1. Hide P1's FocusLayer darkening vignette from P2's camera.
        if (!P2HarpoonFocus.IsP2UsingGlobalFocus)
        {
            var p1 = SecondDiver.Player1;
            var fl = p1 != null && p1.PlayerFocusLayer != null
                ? p1.PlayerFocusLayer
                : (Singleton<FocusLayer>.hasInstance ? Singleton<FocusLayer>.Instance : null);
            if (fl != null && fl.gameObject.activeInHierarchy && fl.m_SpriteRenderer != null && !fl.m_SpriteRenderer.forceRenderingOff)
            {
                fl.m_SpriteRenderer.forceRenderingOff = true;
                _hidFocusLayerRenderer = fl.m_SpriteRenderer;
            }
        }

        // 2. Suppress P1's shark-grab SpeedLines post-processing on P2's camera.
        if (!P2Grab.Held && _activeSpeedLines.Count > 0)
        {
            foreach (var sl in _activeSpeedLines)
            {
                if (sl == null || sl.m_SpeedLinesPP == null || !sl.m_SpeedLinesPP.active)
                    continue;
                sl.m_SpeedLinesPP.active = false;
                _suppressedSpeedLines.Add(sl.m_SpeedLinesPP);
            }
        }
    }

    private static void RestoreP2CameraSuppressions()
    {
        if (_hidFocusLayerRenderer != null)
        {
            try { _hidFocusLayerRenderer.forceRenderingOff = false; } catch { }
            _hidFocusLayerRenderer = null;
        }
        if (_suppressedSpeedLines.Count > 0)
        {
            for (var i = 0; i < _suppressedSpeedLines.Count; i++)
            {
                try
                {
                    if (_suppressedSpeedLines[i] != null)
                        _suppressedSpeedLines[i].active = true;
                }
                catch { }
            }
            _suppressedSpeedLines.Clear();
        }
    }

    internal static void DrawDivider()
    {
        if (!Active || _dividerWidth == null || _dividerWidth.Value <= 0)
            return;
        var w = Mathf.Clamp(_dividerWidth.Value, 1, 16);
        var cx = (SavedFullRect.x + SavedFullRect.width * 0.5f) * Screen.width;
        var topY = (1f - (SavedFullRect.y + SavedFullRect.height)) * Screen.height;
        var h = SavedFullRect.height * Screen.height;
        var old = GUI.color;
        GUI.color = new Color(0.04f, 0.05f, 0.08f, 0.92f);
        GUI.DrawTexture(new Rect(cx - w * 0.5f, topY, w, h), Texture2D.whiteTexture);
        GUI.color = old;
    }

    internal static void Stop()
    {
        RestoreP2CameraSuppressions();
        if (_rpSubscribed)
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
            RenderPipelineManager.endCameraRendering -= OnEndCameraRendering;
            _rpSubscribed = false;
        }

        if (_p1Cam != null)
        {
            try
            {
                _p1Cam.rect = SavedFullRect;
                if (_p1Cam.orthographic)
                    _p1Cam.orthographicSize = _p1UnscaledOrthoSize;
                else
                    _p1Cam.fieldOfView = _p1UnscaledFov;
            }
            catch { }
        }

        RestoreUiCompositor();

        if (_p2CamGo != null)
        {
            Object.Destroy(_p2CamGo);
            _p2CamGo = null;
        }
        _p2Cam = null;

        RestoreSingleCamCullers();

        var wasActive = Active;
        Active = false;
        _p1Cam = null;
        _p2HasPos = false;
        _p2SnapNext = false;
        _p2Velocity = Vector3.zero;
        _p2ShakeTimer = 0f;
        _p2ShakeDuration = 0f;
        _p2ShakeIntensity = 0f;
        _p2HeadLightState = null;
        _horizon = null;

        if (wasActive)
            Plugin.Logger.LogInfo($"Split-screen stopped; restored P1 camera rect {SavedFullRect}");
    }

    // Maps camera-local [0,1] viewport into full-screen [0,1] using cam.rect.
    // Returns (-10, -10) when behind camera or outside [-0.1, 1.1] so UI stays off-screen.
    internal static Vector2 WorldToFullViewport(Camera cam, Vector3 worldPos)
    {
        if (cam == null)
            return new Vector2(-10f, -10f);
        var vp = cam.WorldToViewportPoint(worldPos);
        if (vp.z <= 0f || vp.x < -0.1f || vp.x > 1.1f || vp.y < -0.1f || vp.y > 1.1f)
            return new Vector2(-10f, -10f);
        var r = cam.rect;
        return new Vector2(r.x + vp.x * r.width, r.y + vp.y * r.height);
    }

    internal static Camera PickCameraForWorldPos(Vector3 worldPos, bool preferP2 = false)
    {
        if (!Active)
            return Camera.main;
        var c1 = _p1Cam != null ? _p1Cam : Camera.main;
        var c2 = _p2Cam;
        if (c2 == null)
            return c1;
        if (c1 == null)
            return c2;

        var vp1 = c1.WorldToViewportPoint(worldPos);
        var in1 = vp1.z > 0f && vp1.x >= -0.05f && vp1.x <= 1.05f && vp1.y >= -0.05f && vp1.y <= 1.05f;
        var vp2 = c2.WorldToViewportPoint(worldPos);
        var in2 = vp2.z > 0f && vp2.x >= -0.05f && vp2.x <= 1.05f && vp2.y >= -0.05f && vp2.y <= 1.05f;

        if (preferP2)
        {
            if (in2) return c2;
            if (in1) return c1;
            return c2;
        }
        if (in1 && !in2) return c1;
        if (in2 && !in1) return c2;
        if (in1 && in2)
        {
            var p1 = SecondDiver.Player1;
            var p2 = SecondDiver.Player2;
            if (p1 != null && p2 != null)
            {
                var d1 = ((Vector2)(worldPos - p1.transform.position)).sqrMagnitude;
                var d2 = ((Vector2)(worldPos - p2.transform.position)).sqrMagnitude;
                return d2 < d1 ? c2 : c1;
            }
            return c1;
        }
        var cd1 = ((Vector2)(worldPos - c1.transform.position)).sqrMagnitude;
        var cd2 = ((Vector2)(worldPos - c2.transform.position)).sqrMagnitude;
        return cd2 < cd1 ? c2 : c1;
    }

    internal static void RunAutomatedTest(Action<bool, string, string> result)
    {
        var p1 = SecondDiver.Player1;
        var p2 = SecondDiver.Player2;
        var camMgr = Singleton<global::CameraManager>.hasInstance ? Singleton<global::CameraManager>.Instance : null;
        if (p1 == null || p2 == null || camMgr == null || camMgr.mainCamera == null)
        {
            result?.Invoke(false, "Split-screen dual cameras", "missing P1, P2, or CameraManager");
            return;
        }

        var origEnabled = _enabled != null && _enabled.Value;
        var origTestOff = TestOff;
        var origForceYield = ForceYieldForTest;
        var origP2Pos = p2.transform.position;
        var p1CamRef = camMgr.mainCamera;

        try
        {
            if (_enabled != null)
                _enabled.Value = true;
            TestOff = false;
            ForceYieldForTest = false;

            Tick(p1, p2);
            LateTick(p1, p2);

            // 1. Verify activation, rects, Camera.main, and detached UICamera.
            var rectsOk = Active && _p1Cam != null && _p2Cam != null && _p1Cam != _p2Cam &&
                          Camera.main == _p1Cam &&
                          Mathf.Abs(_p1Cam.rect.width - SavedFullRect.width * 0.5f) < 0.002f &&
                          Mathf.Abs(_p2Cam.rect.width - SavedFullRect.width * 0.5f) < 0.002f &&
                          Mathf.Abs(_p2Cam.rect.x - (SavedFullRect.x + SavedFullRect.width * 0.5f)) < 0.002f;

            var uiCam = Singleton<MainCanvasManager>.hasInstance ? Singleton<MainCanvasManager>.Instance?.UICamera : null;
            var p1Stack = _p1Cam?.GetUniversalAdditionalCameraData()?.cameraStack;
            var uiDetached = uiCam == null || p1Stack == null || !p1Stack.Contains(uiCam);

            // 2. Teleport P2 30m away from P1 (preferring a direction inside camera bounds) and verify independent tracking + no leashing.
            var farOffset = PickFarOffset(p1.transform.position, camMgr, 30f);
            var farPos = p1.transform.position + farOffset;
            SetDiverPos(p2, farPos);
            _p2SnapNext = true;
            CoopCamera.Tick(p1, p2);
            CoopCamera.Leash(p2);
            LateTick(p1, p2);

            var sepDist = Vector2.Distance(p1.transform.position, p2.transform.position);
            var p2CamDist = _p2Cam != null ? Vector2.Distance(_p2Cam.transform.position, p2.transform.position) : 999f;
            var p1CamDist = _p1Cam != null ? Vector2.Distance(_p1Cam.transform.position, p1.transform.position) : 999f;
            var trackOk = sepDist > 25f && p2CamDist < 5f && p1CamDist < 10f;

            // 3. Mouse-to-world & WorldToFullViewport checks (resolution-independent, including 4K).
            var p1Screen = _p1Cam != null ? _p1Cam.WorldToScreenPoint(p1.transform.position) : Vector3.zero;
            var mouseLeftHalf = p1Screen.x < Screen.width * 0.5f;
            var probeOffset = _p1Cam != null ? Mathf.Max(120f, _p1Cam.pixelWidth * 0.075f) : 120f;
            var aimRight = PlayerCharacter.GetDirectionTargetToMouse(new Vector2(p1Screen.x + probeOffset, p1Screen.y), p1.transform);
            var aimOk = aimRight.x > 0.9f;
            var vp1 = WorldToFullViewport(_p1Cam, p1.transform.position);
            var vp2 = WorldToFullViewport(_p2Cam, p2.transform.position);
            var vpOk = vp1.x > 0f && vp1.x < 0.5f && vp2.x > 0.5f && vp2.x < 1f;

            var mainOk = rectsOk && uiDetached && trackOk && mouseLeftHalf && aimOk && vpOk;
            result?.Invoke(mainOk, "Split-screen dual cameras",
                $"active={Active} rects={rectsOk} uiDetached={uiDetached} sep={sepDist:F1}m " +
                $"p2CamDist={p2CamDist:F2}m p1CamDist={p1CamDist:F2}m p1ScreenX={p1Screen.x:F0}/{Screen.width} " +
                $"aimX={aimRight.x:F2} vp1={vp1.x:F2} vp2={vp2.x:F2}");

            // 4. Clean yield & restore check.
            ForceYieldForTest = true;
            Tick(p1, p2);
            LateTick(p1, p2);
            var yielded = !Active && Mathf.Abs(p1CamRef.rect.width - SavedFullRect.width) < 0.002f;

            ForceYieldForTest = false;
            _p2SnapNext = true;
            Tick(p1, p2);
            LateTick(p1, p2);
            var restored = Active && Mathf.Abs(p1CamRef.rect.width - SavedFullRect.width * 0.5f) < 0.002f;

            result?.Invoke(yielded && restored, "Split-screen yield & restore",
                $"yielded={yielded} restored={restored} rectW={p1CamRef.rect.width:F2}");

            // 5. Mutation check: TestOff disables split-screen and shared CoopCamera leashes P2 back within 25m.
            TestOff = true;
            Tick(p1, p2);
            LateTick(p1, p2);
            var offRectOk = !Active && Mathf.Abs(p1CamRef.rect.width - SavedFullRect.width) < 0.002f;

            SetDiverPos(p2, p1.transform.position + farOffset);
            CoopCamera.Tick(p1, p2);
            CoopCamera.Leash(p2);
            var distAfterLeash = Vector2.Distance(p1.transform.position, p2.transform.position);
            var mutOk = offRectOk && distAfterLeash < 25f;

            result?.Invoke(mutOk, "Split-screen mutation check",
                $"offRectOk={offRectOk} distAfterLeash={distAfterLeash:F1}m (expected < 25m)");
        }
        catch (Exception e)
        {
            result?.Invoke(false, "Split-screen dual cameras", $"exception: {e.Message}");
        }
        finally
        {
            SetDiverPos(p2, origP2Pos);
            TestOff = origTestOff;
            ForceYieldForTest = origForceYield;
            if (_enabled != null)
                _enabled.Value = origEnabled;
            _p2SnapNext = true;
            Tick(p1, p2);
            LateTick(p1, p2);
        }
    }

    private static Vector3 PickFarOffset(Vector3 origin, global::CameraManager camMgr, float distance)
    {
        var candidates = new[]
        {
            new Vector3(distance, 0f, 0f),
            new Vector3(-distance, 0f, 0f),
            new Vector3(0f, -distance, 0f),
            new Vector3(0f, distance, 0f),
        };
        if (camMgr == null || camMgr.ignoreBoundary)
            return candidates[0];
        var b = camMgr.Boundary;
        if (b.size.x <= 0.1f || b.size.x >= 1e20f || b.size.y <= 0.1f || b.size.y >= 1e20f)
            return candidates[0];
        for (var i = 0; i < candidates.Length; i++)
        {
            var p = origin + candidates[i];
            if (p.x >= b.min.x + 8f && p.x <= b.max.x - 8f &&
                p.y >= b.min.y + 8f && p.y <= b.max.y - 8f)
                return candidates[i];
        }
        return candidates[0];
    }

    private static void SetDiverPos(PlayerCharacter diver, Vector3 pos)
    {
        if (diver == null)
            return;
        diver.transform.position = pos;
        var rb = diver.GetComponent<Rigidbody2D>();
        if (rb != null)
        {
            rb.position = pos;
            rb.velocity = Vector2.zero;
        }
    }
}

// ============================================================================
// URP ClearRTRenderFeature skip for detached transparent UI RenderTexture
// ============================================================================
[HarmonyPatch]
internal static class SplitScreenClearRtSkip
{
    private static MethodBase TargetMethod()
    {
        var nested = typeof(ClearRTRenderFeature).GetNestedType("CustomRenderPass",
            BindingFlags.NonPublic | BindingFlags.Public);
        return nested?.GetMethod("Execute", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    }

    private static bool Prepare() => TargetMethod() != null;

    private static bool Prefix(ref RenderingData renderingData)
    {
        if (SplitScreenCamera.Active && SplitScreenCamera.IsDetachedUiCamera(renderingData.cameraData.camera))
            return false;
        return true;
    }
}

// ============================================================================
// CameraResolution & OverlayCamera guards to preserve split rects & UI RT
// ============================================================================
[HarmonyPatch(typeof(CameraResolution), nameof(CameraResolution.UpdateCameraRect))]
internal static class SplitScreenCamResUpdateRect
{
    private static void Postfix(CameraResolution __instance, Camera changeCamera) =>
        SplitScreenCamera.OnCameraResolutionUpdated(__instance, changeCamera);
}

[HarmonyPatch(typeof(CameraResolution), nameof(CameraResolution.UpdateCanvasViewRect))]
internal static class SplitScreenCamResUpdateCanvas
{
    private static void Postfix() => SplitScreenCamera.ReapplyUiCameraDetachment();
}

[HarmonyPatch(typeof(OverlayCamera), nameof(OverlayCamera.UpdateCameraStack))]
internal static class SplitScreenOverlayStack
{
    private static void Postfix() => SplitScreenCamera.ReapplyUiCameraDetachment();
}

// ============================================================================
// AutoActivatorJob: keep objects visible in P2's camera viewport active too
// ============================================================================
[HarmonyPatch(typeof(AutoActivatorJob), nameof(AutoActivatorJob.Complete))]
internal static class SplitScreenAutoActivator
{
    private static void Prefix(AutoActivatorJob __instance)
    {
        if (!SplitScreenCamera.Active || __instance == null || __instance.isRequestCompleted)
            return;
        var p2Cam = SplitScreenCamera.CameraForPlayer2;
        if (p2Cam == null)
            return;
        try
        {
            __instance.jobHandle.Complete();
            var results = __instance.ResultDatas;
            var lods = __instance.lodDataForJob;
            if (!results.IsCreated || lods == null)
                return;
            var count = Math.Min(results.Length, lods.Count);
            for (var i = 0; i < count; i++)
            {
                var r = results[i];
                if (r.newLayer == 0 && !r.isZCullOver)
                    continue;
                var mono = lods[i]?.mono;
                if (mono == null)
                    continue;
                var vp = p2Cam.WorldToViewportPoint(mono.transform.position);
                if (vp.z > 0f && vp.x >= -0.25f && vp.x <= 1.25f && vp.y >= -0.25f && vp.y <= 1.25f)
                {
                    r.newLayer = 0;
                    r.isZCullOver = false;
                    results[i] = r;
                }
            }
        }
        catch { }
    }
}

// ============================================================================
// World-to-Viewport UI remapping into the full-screen composited UI canvas
// ============================================================================
[HarmonyPatch(typeof(DamageTextPoolPanel), nameof(DamageTextPoolPanel.LateUpdate))]
internal static class SplitScreenDamageTextLateUpdate
{
    private static void Postfix(DamageTextPoolPanel __instance)
    {
        if (!SplitScreenCamera.Active || __instance == null || __instance.m_OnDamageText == null)
            return;
        try
        {
            var list = __instance.m_OnDamageText;
            for (var i = 0; i < list.Count; i++)
            {
                var info = list[i];
                if (info.targetTransform == null || info.damageText == null)
                    continue;
                var pos = info.targetTransform.position + info.hitPoint;
                var cam = SplitScreenCamera.PickCameraForWorldPos(pos, SplitScreenCamera.IsPlayer2Target(info.targetTransform));
                var v = SplitScreenCamera.WorldToFullViewport(cam, pos);
                info.damageText.rectTransform.anchorMin = v;
                info.damageText.rectTransform.anchorMax = v;
            }
        }
        catch { }
    }
}

[HarmonyPatch(typeof(DamageTextPoolPanel), nameof(DamageTextPoolPanel.ShowDamageText), new[] { typeof(DamageTextInfo) })]
internal static class SplitScreenDamageTextShow
{
    private static void Postfix(DamageTextInfo damageInfo)
    {
        if (!SplitScreenCamera.Active || damageInfo.targetTransform == null || damageInfo.damageText == null)
            return;
        try
        {
            var pos = damageInfo.targetTransform.position + damageInfo.hitPoint;
            var cam = SplitScreenCamera.PickCameraForWorldPos(pos, SplitScreenCamera.IsPlayer2Target(damageInfo.targetTransform));
            var v = SplitScreenCamera.WorldToFullViewport(cam, pos);
            damageInfo.damageText.rectTransform.anchorMin = v;
            damageInfo.damageText.rectTransform.anchorMax = v;
        }
        catch { }
    }
}

[HarmonyPatch(typeof(IndicatorController), nameof(IndicatorController.LateUpdate))]
internal static class SplitScreenIndicatorLateUpdate
{
    private static void Postfix(IndicatorController __instance)
    {
        if (!SplitScreenCamera.Active || __instance == null || __instance.IsCanvasItem || __instance.currentTarget == null)
            return;
        try
        {
            var pos = __instance.currentTarget.position + Vector3.up * (__instance.heightGap + __instance.AddCustomHeight);
            var cam = SplitScreenCamera.PickCameraForWorldPos(pos, SplitScreenCamera.IsPlayer2Target(__instance.currentTarget));
            var v = SplitScreenCamera.WorldToFullViewport(cam, pos);
            var rt = __instance.transform.rectTransform();
            if (rt != null)
            {
                rt.anchorMin = v;
                rt.anchorMax = v;
            }
        }
        catch { }
    }
}

[HarmonyPatch(typeof(EmojiCollection), nameof(EmojiCollection.UpdateEmojiPosition))]
internal static class SplitScreenEmojiUpdate
{
    private static void Postfix(EmojiCollection __instance)
    {
        if (!SplitScreenCamera.Active || __instance == null || __instance.currentTarget == null)
            return;
        try
        {
            var pos = __instance.currentTarget.position;
            var cam = SplitScreenCamera.PickCameraForWorldPos(pos, SplitScreenCamera.IsPlayer2Target(__instance.currentTarget));
            var v = SplitScreenCamera.WorldToFullViewport(cam, pos);
            var rt = __instance.transform.rectTransform();
            if (rt != null)
            {
                rt.anchorMin = v;
                rt.anchorMax = v;
            }
        }
        catch { }
    }
}

[HarmonyPatch(typeof(InputActionIndicatorPanel), nameof(InputActionIndicatorPanel.LateUpdate))]
internal static class SplitScreenInputActionIndicator
{
    private static void Postfix(InputActionIndicatorPanel __instance)
    {
        if (!SplitScreenCamera.Active || __instance == null || __instance.m_TargetTransform == null || __instance.m_RectTransform == null)
            return;
        try
        {
            var pos = __instance.m_TargetTransform.position + __instance.m_Offset;
            var cam = SplitScreenCamera.PickCameraForWorldPos(pos, SplitScreenCamera.IsPlayer2Target(__instance.m_TargetTransform));
            var v = SplitScreenCamera.WorldToFullViewport(cam, pos);
            __instance.m_RectTransform.anchorMin = v;
            __instance.m_RectTransform.anchorMax = v;
        }
        catch { }
    }
}

[HarmonyPatch(typeof(SubHelperUtilPanel), nameof(SubHelperUtilPanel.LateUpdate))]
internal static class SplitScreenSubHelperUtil
{
    private static void Postfix(SubHelperUtilPanel __instance)
    {
        if (!SplitScreenCamera.Active || __instance == null || __instance.m_ShowCount == 0 || __instance.effects == null)
            return;
        try
        {
            foreach (var kv in __instance.effects)
            {
                var data = kv.Value;
                if (data == null || data.targetTransform == null || data.effectRect == null)
                    continue;
                var pos = data.targetTransform.position + __instance.m_Offset;
                var cam = SplitScreenCamera.PickCameraForWorldPos(pos, SplitScreenCamera.IsPlayer2Target(data.targetTransform));
                var v = SplitScreenCamera.WorldToFullViewport(cam, pos);
                data.effectRect.anchorMin = v;
                data.effectRect.anchorMax = v;
            }
        }
        catch { }
    }
}

[HarmonyPatch(typeof(CommandFightUI), nameof(CommandFightUI.LateUpdate))]
internal static class SplitScreenCommandFightUI
{
    private static void Postfix(CommandFightUI __instance)
    {
        if (!SplitScreenCamera.Active || __instance == null || __instance.transform.parent == null || !Singleton<InGameManager>.hasInstance)
            return;
        try
        {
            var p2Fight = SecondDiver.InPlayer2Turn || HarpoonFight.Player2Fighting;
            var pos = Singleton<InGameManager>.Instance.playerCharacterPosition;
            var cam = p2Fight
                ? (SplitScreenCamera.CameraForPlayer2 ?? SplitScreenCamera.CameraForPlayer1)
                : SplitScreenCamera.CameraForPlayer1;
            var v = SplitScreenCamera.WorldToFullViewport(cam, pos);
            var rt = __instance.transform.parent.rectTransform();
            if (rt != null)
            {
                rt.anchorMin = v;
                rt.anchorMax = v;
            }
        }
        catch { }
    }
}

[HarmonyPatch(typeof(WorldToViewportUI), nameof(WorldToViewportUI.Convert))]
internal static class SplitScreenWorldToViewportUI
{
    private static void Postfix(WorldToViewportUI __instance)
    {
        if (!SplitScreenCamera.Active || __instance == null || __instance.target == null || __instance.m_RectTransform == null)
            return;
        try
        {
            var pos = __instance.target.position + __instance.offset;
            var cam = SplitScreenCamera.PickCameraForWorldPos(pos, SplitScreenCamera.IsPlayer2Target(__instance.target));
            var v = SplitScreenCamera.WorldToFullViewport(cam, pos);
            __instance.m_RectTransform.anchorMin = v;
            __instance.m_RectTransform.anchorMax = v;
        }
        catch { }
    }
}

// Keep P1's mouse aiming deadzone proportional to P1's half-width viewport
// (5% of p1Cam.pixelWidth instead of 5% of full Screen.width, which doubled
// the sticky deadzone in split-screen, especially on 4K displays).
[HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.GetDirectionTargetToMouse), new[] { typeof(Vector2), typeof(Transform) })]
internal static class SplitScreenMouseAimDeadzone
{
    private static bool Prefix(Vector2 __0, Transform __1, ref Vector2 __result)
    {
        if (!SplitScreenCamera.Active || __1 == null || __1 is RectTransform)
            return true;
        var p1Cam = SplitScreenCamera.CameraForPlayer1;
        if (p1Cam == null)
            return true;
        var screenPt = p1Cam.WorldToScreenPoint(__1.position);
        var delta = __0 - (Vector2)screenPt;
        if (delta.magnitude < p1Cam.pixelWidth * 0.05f)
        {
            __result = Vector2.zero;
            return false;
        }
        __result = delta.normalized;
        return false;
    }
}

[HarmonyPatch(typeof(GlobalSpeedLinePlayer), nameof(GlobalSpeedLinePlayer.Play))]
internal static class SplitScreenSpeedLinePlayPatch
{
    private static void Postfix(GlobalSpeedLinePlayer __instance) =>
        SplitScreenCamera.RegisterSpeedLines(__instance, true);
}

[HarmonyPatch(typeof(GlobalSpeedLinePlayer), nameof(GlobalSpeedLinePlayer.Stop))]
internal static class SplitScreenSpeedLineStopPatch
{
    private static void Postfix(GlobalSpeedLinePlayer __instance) =>
        SplitScreenCamera.RegisterSpeedLines(__instance, false);
}
