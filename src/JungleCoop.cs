using System;
using System.Collections;
using System.Collections.Generic;
using Common.Contents;
using Common.DataStructure;
using DRInput;
using HarmonyLib;
using JDLC;
using Pathfinding;
using Spine.Unity;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace DaveTheDiverCoop;

// Jungle DLC Co-op:
//  Part 1 — Jungle Above-Water Surface (DR_Jungle_Lobby, DR_Jungle_Beach,
//           DR_Jungle_RPG_Forest, DR_Jungle_RPG_Dungeon_*): spawns an
//           independently driven purple Player 2 JVillageDaveController with
//           walk/dash, kickboard ride toggle, interaction, building sync,
//           leash, and a floating "P2" label.
//  Part 2 — Jungle Evening Grill / Sushi Bar (DR_Jungle_SushiBar): spawns an
//           independently driven purple Player 2 JungleSushiBarStaffDave on
//           A* nav graph 1 with walk/dash, monkey-whacking, grill fanning,
//           dish/skewer pickup & customer serving without touching P1's UI.
//  Part 3 — Jungle Underwater Dive Fixes (DR_Jungle_Lake, DR_Jungle_Lake_Mahoni):
//           isolates P2's cloned InGameMetaGunSystem & duplicate MetagunFloatingUI,
//           syncs P1's Hazard Shield & Sunang Emitter onto P2, and prevents
//           MahoniMermanNetBullet / ProjectileQTEProxy hits on P2 from hijacking P1.
internal static class JungleCoop
{
    private static readonly Color P2Tint = new(0.84f, 0.68f, 1f, 1f);

    private static string _scene = string.Empty;
    private static float _nextSearch;
    private static float _nextTintSync;

    // Part 1: Jungle Surface
    private static JVillageDaveController _p1Village, _p2Village;
    private static JVillageLobbyMove _p2VillageMove;
    private static bool _villageFailed;
    private static bool _wasInBuilding;
    private static float _p2InteractStartTime;
    private static JungleInteractableBase _p2CommandInteractable;

    // Part 2: Jungle Evening Sushi Bar
    private static JungleSushiBarStaffDave _p1Sushi, _p2Sushi;
    private static bool _sushiFailed;
    private static bool _sushiTrashConsumed;

    // Part 3: Jungle Dive
    private static IntPtr _lastMetaGunCheckedP2;
    private static GameObject _mahoniNetAnchor;

    // Owned cloned materials to clean up on despawn.
    private static readonly List<Material> _ownedMaterials = new();

    // Floating P2 label style.
    private static GUIStyle _labelStyle;

    internal static bool InJungleSurface =>
        _p1Village != null || IsJungleSurfaceScene(SceneManager.GetActiveScene().name);

    internal static bool InJungleSushi =>
        _p1Sushi != null || SceneManager.GetActiveScene().name == "DR_Jungle_SushiBar" ||
        SceneLoaderManagedLocalSingleton<JungleSushiBarSceneManager>.hasInstance;

    internal static bool Active =>
        (_p2Village != null && _p2Village.LobbyStateMachine != null) ||
        (_p2Sushi != null && _p2Sushi.DaveStateMachine != null);

    internal static bool CanDrive =>
        (_p2Village != null && CanDriveVillage()) ||
        (_p2Sushi != null && CanDriveSushi());

    internal static JVillageDaveController Player1Village => _p1Village;
    internal static JVillageDaveController Player2Village => _p2Village;
    internal static JungleSushiBarStaffDave Player1Sushi => _p1Sushi;
    internal static JungleSushiBarStaffDave Player2Sushi => _p2Sushi;

    internal static bool IsPlayer2Village(JVillageDaveController c) =>
        c != null && _p2Village != null && c.Ptr() == _p2Village.Ptr();

    internal static bool IsPlayer2Sushi(JungleSushiBarStaffDave c) =>
        c != null && _p2Sushi != null && c.Ptr() == _p2Sushi.Ptr();

    private static bool IsJungleSurfaceScene(string scene)
    {
        if (string.IsNullOrEmpty(scene))
            return false;
        return scene == "DR_Jungle_Lobby" ||
               scene == "DR_Jungle_Beach" ||
               scene.StartsWith("DR_Jungle_RPG_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsChangingScene()
    {
        try
        {
            return Singleton<GlobalSceneLoader>.hasInstance &&
                   Singleton<GlobalSceneLoader>.Instance.sceneLoader != null &&
                   Singleton<GlobalSceneLoader>.Instance.sceneLoader.IsChangingScene;
        }
        catch
        {
            return false;
        }
    }

    internal static void Tick()
    {
        try
        {
            var scene = SceneManager.GetActiveScene().name;
            if (scene != _scene)
            {
                _scene = scene;
                Despawn("scene changed");
                _p1Village = null;
                _p1Sushi = null;
                _villageFailed = false;
                _sushiFailed = false;
                _wasInBuilding = false;
                _lastMetaGunCheckedP2 = IntPtr.Zero;
                ClearMahoniNetAnchor();
            }

            // Part 3: Underwater Jungle dive fixes run whenever both divers exist.
            if (SecondDiver.Player1 != null && SecondDiver.Player2 != null)
                TickJungleDive(SecondDiver.Player1, SecondDiver.Player2);
            else
                ClearMahoniNetAnchor();

            if (!P2Keys.Joined)
            {
                if (_p2Village != null || _p2Sushi != null)
                    Despawn("player 2 left");
                return;
            }

            if (IsChangingScene())
                return;

            // Part 2: Jungle Evening Sushi Bar
            if (InJungleSushi)
            {
                TickJungleSushi(scene);
                return;
            }

            // Part 1: Jungle Above-Water Surface (Lobby, Beach, RPG Forest / Dungeons)
            if (InJungleSurface || JungleVillageSceneContextProvider.HasInstance)
            {
                TickJungleSurface(scene);
            }
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"Jungle co-op: {exception.Message}");
        }
    }

    internal static void LateTick()
    {
        if (_p2Village != null)
            RefreshSpineColor(_p2Village.gameObject);
        else if (_p2Sushi != null)
            RefreshSpineColor(_p2Sushi.gameObject);
    }

    // =========================================================================
    // Part 1: Jungle Above-Water Surface
    // =========================================================================

    private static void TickJungleSurface(string scene)
    {
        if (_p1Village == null)
        {
            if (Time.realtimeSinceStartup < _nextSearch)
                return;
            _nextSearch = Time.realtimeSinceStartup + 0.5f;

            var ctx = JungleVillageSceneContextProvider.HasInstance
                ? JungleVillageSceneContextProvider.Current
                : null;
            if (ctx != null && !ctx.IsSceneReady)
                return;

            var found = ctx?.DaveController;
            if (found == null)
            {
                foreach (var cand in Object.FindObjectsByType<JVillageDaveController>(FindObjectsSortMode.None))
                {
                    if (cand != null && !IsPlayer2Village(cand) && !cand.name.Contains("(Player 2)"))
                    {
                        found = cand;
                        break;
                    }
                }
            }
            if (found == null || !found.gameObject.activeInHierarchy ||
                found.LobbyStateMachine == null || found.LobbyStateMachine.currentState == null)
                return;

            _p1Village = found;
            _wasInBuilding = IsVillageInBuilding();
            Plugin.Logger.LogInfo($"Jungle surface co-op: found Player 1 ({_p1Village.name}) in {scene}");
        }

        if (_p2Village == null && !_villageFailed)
            SpawnJungleSurface();

        if (_p2Village == null || _p2Village.LobbyStateMachine == null)
            return;

        KeepPlayerOneVillageSingletons();
        SyncVillageBuildingAndLeash();

        if (Time.realtimeSinceStartup >= _nextTintSync)
        {
            _nextTintSync = Time.realtimeSinceStartup + 0.25f;
            RefreshSpineColor(_p2Village.gameObject);
        }

        if (!CanDriveVillage())
        {
            StopVillageP2();
            return;
        }

        DriveJungleSurface();
    }

    private static bool IsVillageInBuilding()
    {
        try
        {
            return SceneLoaderManagedLocalSingleton<JungleVillageSceneManager>.hasInstance &&
                   SceneLoaderManagedLocalSingleton<JungleVillageSceneManager>.instance.IsInBuilding;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsVillageInputLocked()
    {
        try
        {
            if (SceneLoaderManagedLocalSingleton<JungleVillageSceneManager>.hasInstance)
            {
                var mgr = SceneLoaderManagedLocalSingleton<JungleVillageSceneManager>.instance;
                if (mgr.InputLock != null && mgr.InputLock.IsEnable)
                    return true;
            }
            if (SceneLoaderManagedLocalSingleton<JungleBeachSceneManager>.hasInstance)
            {
                var mgr = SceneLoaderManagedLocalSingleton<JungleBeachSceneManager>.instance;
                if (mgr.InputLock != null && mgr.InputLock.IsEnable)
                    return true;
            }
            if (SceneLoaderManagedLocalSingleton<JungleRPGSceneManager>.hasInstance)
            {
                var mgr = SceneLoaderManagedLocalSingleton<JungleRPGSceneManager>.instance;
                if (mgr.InputLock != null && mgr.InputLock.IsEnable)
                    return true;
            }
            var broker = JungleVillageInputBroker.Instance;
            if (broker != null)
            {
                if (broker.Handler != null && !broker.Handler.enabled)
                    return true;
                var lockComp = broker.GetComponentInChildren<ActionLock_Dave>(false);
                if (lockComp != null && lockComp.enabled && lockComp.gameObject.activeInHierarchy)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static bool CanDriveVillage()
    {
        if (_p1Village == null || _p2Village == null || _p2Village.LobbyStateMachine == null)
            return false;
        if (!_p1Village.gameObject.activeInHierarchy || !_p1Village.enabled)
            return false;
        if (!_p2Village.gameObject.activeInHierarchy)
            return false;
        if (StoryCoop.InStory || IsChangingScene() || IsVillageInputLocked())
            return false;
        if (_p1Village.canNotInputReason != null && _p1Village.canNotInputReason.HasAnyReason())
            return false;
        var p1Sm = _p1Village.LobbyStateMachine;
        if (p1Sm != null && p1Sm.currentState != null)
        {
            var st = p1Sm.CurrentStateType;
            if (st == StateMachineType.HouseWakeUp || st == StateMachineType.PlayAnimation)
                return false;
        }
        return true;
    }

    private static void SpawnJungleSurface()
    {
        GameObject holder = null;
        try
        {
            var srcObj = _p1Village.gameObject;
            holder = new GameObject("JungleP2VillageHolder");
            holder.SetActive(false);

            // Clone under an inactive holder so Awake/OnEnable/Start do NOT fire until sanitized.
            var copy = Object.Instantiate(srcObj, holder.transform);
            copy.name = srcObj.name + " (Player 2)";

            // Strip "Player" tag & layer so P2 never triggers building doors, camera zones,
            // or JungleVillageDivingSequencer.StartDivingSequence OverlapSphere checks.
            SanitizeTagAndLayer(copy);

            // Destroy components that would hijack global singletons, audio, AI, or input.
            // Remove SimpleSmoothModifier before Seeker (Seeker has a RequireComponent dependency).
            // Crucially, strip ANY LocalMonoSingleton<> / Singleton<> component (e.g. PlayerVolumeManager
            // on the StateMachine child GameObject, JungleCreatureRadar on InsectRadar) BEFORE activation;
            // otherwise LocalMonoSingleton.Awake() calls Object.Destroy(base.gameObject) and wipes out
            // P2's StateMachine GameObject along with JVillageLobbyStateMachine!
            DestroyAllImmediate<AudioListenerRegister>(copy);
            DestroyAllImmediate<AudioListener>(copy);
            DestroyAllImmediate<NPCAIRunner>(copy);
            DestroyAllImmediate<SimpleSmoothModifier>(copy);
            DestroyAllImmediate<AIPath>(copy);
            DestroyAllImmediate<Seeker>(copy);
            DestroyAllImmediate<JungleMoveByRequest>(copy);
            DestroyAllImmediate<Handler_Dave>(copy);
            DestroyAllImmediate<ActionLock_Dave>(copy);
            DestroyAllSingletonsImmediate(copy);

            _p2Village = copy.GetComponent<JVillageDaveController>();
            if (_p2Village == null)
            {
                Object.Destroy(copy);
                Object.Destroy(holder);
                _villageFailed = true;
                return;
            }

            // Place beside P1 before activating.
            var spawnPos = FindSafeVillagePositionBeside(_p1Village.transform.position, IsVillageInBuilding());
            copy.transform.position = spawnPos;
            copy.transform.rotation = _p1Village.transform.rotation;
            copy.transform.localScale = _p1Village.transform.localScale;

            // Reparent to P1's active parent -> Awake runs now with IsPlayer2Village(_p2Village) == true.
            copy.transform.SetParent(srcObj.transform.parent, worldPositionStays: true);
            copy.SetActive(true);
            Object.Destroy(holder);
            holder = null;

            // Prevent P1 and P2 3D colliders from physically shoving each other.
            IgnoreCollisions3D(srcObj, copy);

            // Ensure P2 is NEVER registered with any InputBroker or MissionManager.
            UnregisterVillageInput(_p2Village);

            // Sync equipped gathering tools (axe/pickaxe) without registering DREventManager listener.
            try { _p2Village.RebuildTools(); } catch { }

            _p2VillageMove = _p2Village.GetComponentInChildren<JVillageLobbyMove>(true);
            if (_p2Village.LobbyStateMachine != null)
            {
                var p1Move = _p1Village.GetComponentInChildren<JVillageLobbyMove>(true);
                if (p1Move != null)
                    _p2Village.LobbyStateMachine.SetCustomizedSpeedRate(p1Move.customizedSpeedRate);
                _p2Village.LobbyStateMachine.SetNavGraphIndex(IsVillageInBuilding() ? 2 : 0);
                _p2Village.SetIdle(true);
            }

            // Apply distinctive purple Spine tint & cloned material overrides.
            ApplyPurpleSpineVisuals(copy);
            KeepPlayerOneVillageSingletons();

            Plugin.Logger.LogInfo(
                $"Jungle surface co-op: spawned purple Player 2 at {copy.transform.position} (sm={_p2Village.LobbyStateMachine != null}, move={_p2VillageMove != null})");
        }
        catch (Exception exception)
        {
            _villageFailed = true;
            if (holder != null)
                try { Object.Destroy(holder); } catch { }
            if (_p2Village != null)
            {
                try { Object.Destroy(_p2Village.gameObject); } catch { }
                _p2Village = null;
            }
            Plugin.Logger.LogWarning($"Jungle surface co-op spawn failed: {exception}");
        }
    }

    private static void UnregisterVillageInput(JVillageDaveController p2)
    {
        if (p2 == null)
            return;
        try
        {
            JungleVillageInputBroker.Instance?.UnregisterInputContainer(p2);
            if (JungleVillageSceneContextProvider.HasInstance)
                JungleVillageSceneContextProvider.Current?.InputBroker?.UnregisterInputContainer(p2);
            if (SceneLoaderManagedLocalSingleton<JungleRPGSceneManager>.hasInstance)
                SceneLoaderManagedLocalSingleton<JungleRPGSceneManager>.instance?.InputBroker?.UnregisterInputContainer(p2);
            if (Singleton<MissionManager>.hasInstance)
                Singleton<MissionManager>.Instance.RemoveMissionEventListener(p2);
        }
        catch { }
    }

    private static void KeepPlayerOneVillageSingletons()
    {
        if (_p1Village == null || _p2Village == null)
            return;
        try
        {
            UnregisterVillageInput(_p2Village);

            if (NPCAIRunner.Player == null || NPCAIRunner.Player.Ptr() == _p2Village.transform.Ptr())
                NPCAIRunner.Player = _p1Village.transform;
            if (NPCAIRunner.DaveController == null || NPCAIRunner.DaveController.Ptr() == _p2Village.Ptr())
                NPCAIRunner.DaveController = _p1Village;

            if (EmojiPanel.Instance != null)
            {
                var p2Anchor = _p2Village.UIAnchor != null ? _p2Village.UIAnchor : _p2Village.transform;
                var cur = EmojiPanel.Instance.DaveEmojiTransform;
                if (cur != null && (cur.Ptr() == p2Anchor.Ptr() || cur.Ptr() == _p2Village.transform.Ptr()))
                    EmojiPanel.Instance.DaveEmojiTransform = _p1Village.UIAnchor != null ? _p1Village.UIAnchor : _p1Village.transform;
            }

            if (LocalMonoSingleton<JungleVillageCanvasManager>.hasInstance)
            {
                var indicator = LocalMonoSingleton<JungleVillageCanvasManager>.instance?.GetUI<JungleWorldIndicatorPanel>();
                if (indicator != null && indicator.DaveTransform != null && indicator.DaveTransform.Ptr() == _p2Village.transform.Ptr())
                    indicator.DaveTransform = _p1Village.transform;
            }
        }
        catch { }
    }

    private static void SyncVillageBuildingAndLeash()
    {
        if (_p1Village == null || _p2Village == null || _p2Village.LobbyStateMachine == null)
            return;

        var inBuilding = IsVillageInBuilding();
        var p1Pos = _p1Village.transform.position;
        var p2Pos = _p2Village.transform.position;
        var p2Sm = _p2Village.LobbyStateMachine;

        // Match P1 scale (buildings scale Dave down to ~0.55x).
        if ((_p2Village.transform.localScale - _p1Village.transform.localScale).sqrMagnitude > 0.0001f)
            _p2Village.transform.localScale = _p1Village.transform.localScale;

        // Sync visibility if P1 is hidden (e.g. photo zone / housing edit / sync actor).
        var p1Visible = _p1Village.MeshRenderer == null || _p1Village.MeshRenderer.enabled;
        if (_p2Village.MeshRenderer != null && _p2Village.MeshRenderer.enabled != p1Visible)
            _p2Village.MeshRenderer.enabled = p1Visible;

        var buildingChanged = inBuilding != _wasInBuilding;
        if (buildingChanged)
        {
            _wasInBuilding = inBuilding;
            if (inBuilding)
            {
                if (p2Sm.IsRideState)
                {
                    p2Sm.ResetKickboard();
                    p2Sm.ForceChangeAppearanceState(AppearanceState.Normal);
                    RestoreP1RideUI();
                }
                p2Sm.SetNavGraphIndex(2);
            }
            else
            {
                p2Sm.SetNavGraphIndex(0);
            }

            var p1Move = _p1Village.GetComponentInChildren<JVillageLobbyMove>(true);
            if (p1Move != null)
                p2Sm.SetCustomizedSpeedRate(p1Move.customizedSpeedRate);
        }

        var dist = Vector3.Distance(p1Pos, p2Pos);
        var dy = Mathf.Abs(p1Pos.y - p2Pos.y);
        var maxDist = inBuilding ? 14f : 18f;

        if (buildingChanged || dist > maxDist || dy > 3f)
        {
            var dest = FindSafeVillagePositionBeside(p1Pos, inBuilding);
            _p2Village.transform.position = dest;
            if (!inBuilding)
                p2Sm.MoveToByNav(dest, isTeleportable: true);
            p2Sm.ResetLocomotionState();
            if (p2Sm.CurrentStateType != StateMachineType.Idle)
                p2Sm.ChangeState(StateMachineType.Idle);
        }
    }

    private static Vector3 FindSafeVillagePositionBeside(Vector3 p1Pos, bool inBuilding)
    {
        var offsets = new[]
        {
            new Vector3(-1.25f, 0f, 0f),
            new Vector3(1.25f, 0f, 0f),
            new Vector3(0f, 0f, -1.25f),
            new Vector3(0f, 0f, 1.25f),
        };

        var astar = AstarPath.active;
        if (astar != null && astar.graphs != null && astar.graphs.Length > 0)
        {
            var graphIdx = inBuilding && astar.graphs.Length > 2 ? 2 : 0;
            var graph = astar.graphs[graphIdx];
            if (graph != null)
            {
                foreach (var off in offsets)
                {
                    var cand = p1Pos + off;
                    var nn = graph.GetNearest(cand, NNConstraint.None);
                    if (nn.node != null && (nn.position - cand).sqrMagnitude < 0.64f)
                        return nn.position;
                }
                var fallback = graph.GetNearest(p1Pos, NNConstraint.None);
                if (fallback.node != null)
                    return fallback.position;
            }
        }
        return p1Pos + offsets[0];
    }

    private static void StopVillageP2()
    {
        if (_p2Village == null || _p2Village.LobbyStateMachine == null)
            return;
        var sm = _p2Village.LobbyStateMachine;
        sm.SetDirectionInput(Vector2.zero, JungleDetectMoveState.Idle);
        if (sm.CurrentStateType == StateMachineType.Move || sm.CurrentStateType == StateMachineType.RideMove)
            sm.ChangeState(StateMachineType.Idle);
    }

    private static void DriveJungleSurface()
    {
        var sm = _p2Village.LobbyStateMachine;
        var curState = sm.CurrentStateType;

        // If P2 is currently playing an interaction or ride transition, handle command hold/release
        // and enforce a safety timeout so P2 can never get stuck permanently.
        if (curState == StateMachineType.Interaction)
        {
            if (_p2CommandInteractable != null && _p2CommandInteractable.HasInteractionCommand)
            {
                var cmd = _p2CommandInteractable.GetCommand();
                if (cmd != null)
                {
                    if (P2Keys.Held(P2Keys.Action.Interact) || P2Keys.Held(P2Keys.Action.Ok))
                        try { cmd.HoldExecute(); } catch { }
                    if (P2Keys.Released(P2Keys.Action.Interact) || P2Keys.Released(P2Keys.Action.Ok))
                    {
                        try { cmd.UpExecute(); } catch { }
                        _p2CommandInteractable = null;
                    }
                }
            }
            if (Time.realtimeSinceStartup - _p2InteractStartTime > 4f)
            {
                _p2CommandInteractable = null;
                sm.ResetLocomotionState();
                sm.ChangeState(StateMachineType.Idle);
            }
            return;
        }
        _p2CommandInteractable = null;

        if (curState == StateMachineType.AppearanceTransition)
            return;

        // Kickboard ride toggle on P2 (Item key / Y button), when outside and allowed.
        if (P2Keys.Pressed(P2Keys.Action.Item) && !IsVillageInBuilding() &&
            _p2Village.ModifiedHeightTrigger == null &&
            (_p1Village.canNotRideReason == null || !_p1Village.canNotRideReason.HasAnyReason()) &&
            (curState == StateMachineType.Idle || curState == StateMachineType.Move || curState == StateMachineType.RideMove))
        {
            try
            {
                sm.SwitchSetRideToggle();
                RestoreP1RideUI();
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning($"Jungle surface co-op ride toggle: {e.Message}");
            }
            return;
        }

        // Interaction on P2 (Interact or Ok key).
        if (P2Keys.Pressed(P2Keys.Action.Interact) || P2Keys.Pressed(P2Keys.Action.Ok))
        {
            if (TryVillageInteract())
                return;
        }

        // Movement: JVillageLobbyMove maps input.x -> world X, input.y -> world Z directly.
        var move = P2Keys.Move;
        var hasMove = move.sqrMagnitude > 0.01f;
        var dashing = P2Keys.Held(P2Keys.Action.Dash);

        if (!hasMove)
        {
            sm.SetDirectionInput(Vector2.zero, JungleDetectMoveState.Idle);
            return;
        }

        var moveState = sm.IsRideState
            ? (dashing ? JungleDetectMoveState.RideDash : JungleDetectMoveState.RideWalk)
            : (dashing ? JungleDetectMoveState.Dash : JungleDetectMoveState.Walk);

        sm.SetDirectionInput(move, moveState);

        // Inside a building: JVillageLobbyStateMachine.MoveToByNav only queries graph 2 when
        // cachedAIRunner.placeType == Inside (which we stripped on P2). Step P2 along graph 2 directly.
        if (IsVillageInBuilding())
            StepVillageInsideBuilding(move, dashing);
    }

    private static void StepVillageInsideBuilding(Vector2 move, bool dashing)
    {
        var astar = AstarPath.active;
        if (astar == null || astar.graphs == null || astar.graphs.Length <= 2 || astar.graphs[2] == null)
            return;

        var speed = dashing ? new Vector3(5.5f, 0f, 5.5f) : new Vector3(3.2f, 0f, 3.2f);
        var rate = 1f;
        if (_p2VillageMove != null)
        {
            speed = dashing ? _p2VillageMove.dashSpeed : _p2VillageMove.moveSpeed;
            rate = _p2VillageMove.customizedSpeedRate;
        }

        var dir = new Vector3(move.x, 0f, move.y).normalized;
        var step = Vector3.Scale(dir, speed * rate) * Time.deltaTime;
        var nextPos = _p2Village.transform.position + step;

        var nn = astar.graphs[2].GetNearest(nextPos, NNConstraint.None);
        if (nn.node != null && (nn.position - nextPos).sqrMagnitude < 0.25f)
            _p2Village.transform.position = nn.position;
    }

    private static bool TryVillageInteract()
    {
        if (_p1Village == null || _p2Village == null || _p2Village.LobbyStateMachine == null)
            return false;

        // Avoid colliding with P1 while P1 is already mid-interaction or in a modal/dialogue.
        if (_p1Village.LobbyStateMachine != null &&
            _p1Village.LobbyStateMachine.CurrentStateType == StateMachineType.Interaction)
            return false;

        var pivot = _p2Village._InteractionPivot != null ? _p2Village._InteractionPivot.position : _p2Village.transform.position;
        JungleInteractableBase best = null;
        var bestSqr = 2.4f * 2.4f;

        try { _p2Village.RebuildTools(); } catch { }

        var candidates = Object.FindObjectsByType<JungleInteractableBase>(FindObjectsSortMode.None);
        for (var i = 0; i < candidates.Length; i++)
        {
            var cand = candidates[i];
            if (cand == null || !cand.enabled || !cand.gameObject.activeInHierarchy)
                continue;
            if (cand.InputType != InteracionInputType.Main)
                continue;
            // Do not let P2 solo-trigger building door transitions.
            if (cand.GetComponentInParent<JungleVilBuildingBehaviour>() != null)
                continue;

            var sqr = (cand.Position - pivot).sqrMagnitude;
            if (sqr >= bestSqr)
                continue;

            try
            {
                if (!cand.CanInteract(_p2Village) || cand.CanInteractState != CanInteractionState.CanInteract)
                    continue;
            }
            catch
            {
                continue;
            }

            bestSqr = sqr;
            best = cand;
        }

        if (best == null)
            return false;

        try
        {
            var sm = _p2Village.LobbyStateMachine;
            var toTarget = best.Position - pivot;
            toTarget.y = 0f;
            if (toTarget.sqrMagnitude > 0.001f)
                sm.SetLookAt(toTarget.normalized);

            if (sm.IsRideState)
            {
                sm.ResetKickboard();
                sm.ForceChangeAppearanceState(AppearanceState.Normal);
                RestoreP1RideUI();
            }

            best.IsForwards = true;
            _p2Village.CurrentInteractable = best;
            best.OnInteractConfirmed(_p2Village);

            _p2InteractStartTime = Time.realtimeSinceStartup;
            sm.ChangeState(StateMachineType.Interaction);

            if (best.HasInteractionCommand)
            {
                _p2CommandInteractable = best;
                best.GetCommand()?.DownExecute();
            }
            return true;
        }
        catch (Exception e)
        {
            Plugin.Logger.LogWarning($"Jungle surface co-op interact: {e.Message}");
            return false;
        }
    }

    private static void RestoreP1RideUI()
    {
        if (_p1Village == null)
            return;
        try { UIContext.Set(UIKey.IsRide, _p1Village.IsOnKickboard); } catch { }
    }

    // =========================================================================
    // Part 2: Jungle Evening Grill / Sushi Bar (DR_Jungle_SushiBar)
    // =========================================================================

    private static void TickJungleSushi(string scene)
    {
        if (_p1Sushi == null)
        {
            if (Time.realtimeSinceStartup < _nextSearch)
                return;
            _nextSearch = Time.realtimeSinceStartup + 0.5f;

            if (!SceneLoaderManagedLocalSingleton<JungleSushiBarSceneManager>.hasInstance)
                return;
            var mgr = SceneLoaderManagedLocalSingleton<JungleSushiBarSceneManager>.instance;
            if (mgr == null || !mgr.IsSceneReady || mgr.Dave == null)
                return;
            if (!mgr.Dave.gameObject.activeInHierarchy || mgr.Dave.DaveStateMachine == null)
                return;

            _p1Sushi = mgr.Dave;
            Plugin.Logger.LogInfo($"Jungle sushi co-op: found Player 1 ({_p1Sushi.name}) in {scene}");
        }

        if (_p2Sushi == null && !_sushiFailed)
            SpawnJungleSushi();

        if (_p2Sushi == null || _p2Sushi.DaveStateMachine == null)
            return;

        KeepPlayerOneSushiSingletons();

        if (Time.realtimeSinceStartup >= _nextTintSync)
        {
            _nextTintSync = Time.realtimeSinceStartup + 0.25f;
            RefreshSpineColor(_p2Sushi.gameObject);
        }

        if (!CanDriveSushi())
        {
            _p2Sushi.DaveStateMachine.SetDirectionInput(Vector2.zero, isDash: false, isTired: false);
            return;
        }

        DriveJungleSushi();
    }

    private static bool CanDriveSushi()
    {
        if (_p1Sushi == null || _p2Sushi == null || _p2Sushi.DaveStateMachine == null)
            return false;
        if (!_p1Sushi.gameObject.activeInHierarchy || !_p2Sushi.gameObject.activeInHierarchy)
            return false;
        if (StoryCoop.InStory || IsChangingScene())
            return false;

        try
        {
            if (SceneLoaderManagedLocalSingleton<JungleSushiBarSceneManager>.hasInstance)
            {
                var mgr = SceneLoaderManagedLocalSingleton<JungleSushiBarSceneManager>.instance;
                if (mgr.daveActionLocker != null && mgr.daveActionLocker.enabled && mgr.daveActionLocker.gameObject.activeInHierarchy)
                    return false;
                if (mgr.closeDaveActionLocker != null && mgr.closeDaveActionLocker.enabled && mgr.closeDaveActionLocker.gameObject.activeInHierarchy)
                    return false;
                if (mgr.Handler != null && !mgr.Handler.enabled)
                    return false;
            }
        }
        catch { }

        return true;
    }

    private static void SpawnJungleSushi()
    {
        GameObject holder = null;
        try
        {
            var srcObj = _p1Sushi.gameObject;
            holder = new GameObject("JungleP2SushiHolder");
            holder.SetActive(false);

            // Clone inactive first so Awake/Start/OnEnable don't run until sanitized.
            var copy = Object.Instantiate(srcObj, holder.transform);
            copy.name = srcObj.name + " (Player 2)";

            SanitizeTagAndLayer(copy);
            DestroyAllImmediate<AudioListenerRegister>(copy);
            DestroyAllImmediate<AudioListener>(copy);
            DestroyAllImmediate<Handler_Dave>(copy);
            DestroyAllImmediate<ActionLock_Dave>(copy);
            DestroyAllImmediate<SimpleSmoothModifier>(copy);
            DestroyAllImmediate<AIPath>(copy);
            DestroyAllImmediate<Seeker>(copy);
            DestroyAllSingletonsImmediate(copy);

            _p2Sushi = copy.GetComponent<JungleSushiBarStaffDave>();
            if (_p2Sushi == null)
            {
                Object.Destroy(copy);
                Object.Destroy(holder);
                _sushiFailed = true;
                return;
            }

            // Disable trigger children that would passively toggle P1's workplace/seat prompts.
            if (_p2Sushi.hallInteractionTrigger != null)
                _p2Sushi.hallInteractionTrigger.SetActive(false);
            if (_p2Sushi.kitchenInteractionTrigger != null)
                _p2Sushi.kitchenInteractionTrigger.SetActive(false);

            var spawnPos = FindSafeSushiPositionBeside(_p1Sushi.transform.position);
            copy.transform.position = spawnPos;
            copy.transform.rotation = _p1Sushi.transform.rotation;
            copy.transform.localScale = _p1Sushi.transform.localScale;

            // Reparent to P1's active parent -> Awake runs now.
            copy.transform.SetParent(srcObj.transform.parent, worldPositionStays: true);
            copy.SetActive(true);
            Object.Destroy(holder);
            holder = null;

            // Prevent P1 and P2 3D colliders from physically shoving each other.
            IgnoreCollisions3D(srcObj, copy);

            // Initialize P2's state machine on A* nav graph 1 & own DaveMoveValue.
            _p2Sushi.Init();
            if (_p2Sushi.daveMoveValue != null)
                _p2Sushi.daveMoveValue.Init();
            if (_p2Sushi.DaveStateMachine != null)
            {
                _p2Sushi.DaveStateMachine.SetNavGraphIndex(1);
                _p2Sushi.DaveStateMachine.SetCustomizedSpeedRate(1f);
                _p2Sushi.DaveStateMachine.ChangeState(StateMachineType.Idle);
            }

            // Disable JungleSushiBarStaffDave's Update() so it never calls RefreshCurrentInteractable
            // (which toggles P1's workplace/customer UI prompts) or accesses P1's actionInfoUI.
            // P2's JVillageStateMachine is its own component and continues updating normally.
            _p2Sushi.enabled = false;
            try
            {
                DREventManager.RemoveListener<JungleSushiBarMenuOrderQueueEvent>(_p2Sushi);
                DREventManager.RemoveListener<JungleSushiBarStaffEvent>(_p2Sushi);
                DREventManager.RemoveListener<JungleMenuEvent>(_p2Sushi);
            }
            catch { }

            ApplyPurpleSpineVisuals(copy);
            KeepPlayerOneSushiSingletons();

            Plugin.Logger.LogInfo($"Jungle sushi co-op: spawned purple Player 2 at {copy.transform.position}");
        }
        catch (Exception exception)
        {
            _sushiFailed = true;
            if (holder != null)
                try { Object.Destroy(holder); } catch { }
            if (_p2Sushi != null)
            {
                try { Object.Destroy(_p2Sushi.gameObject); } catch { }
                _p2Sushi = null;
            }
            Plugin.Logger.LogWarning($"Jungle sushi co-op spawn failed: {exception}");
        }
    }

    private static Vector3 FindSafeSushiPositionBeside(Vector3 p1Pos)
    {
        var offsets = new[]
        {
            new Vector3(-1.2f, 0f, 0f),
            new Vector3(1.2f, 0f, 0f),
            new Vector3(0f, 0f, -1.2f),
            new Vector3(0f, 0f, 1.2f),
        };
        var astar = AstarPath.active;
        if (astar != null && astar.graphs != null && astar.graphs.Length > 1 && astar.graphs[1] != null)
        {
            var graph = astar.graphs[1];
            foreach (var off in offsets)
            {
                var cand = p1Pos + off;
                var nn = graph.GetNearest(cand, NNConstraint.None);
                if (nn.node != null && (nn.position - cand).sqrMagnitude < 0.64f)
                    return nn.position;
            }
            var fb = graph.GetNearest(p1Pos, NNConstraint.None);
            if (fb.node != null)
                return fb.position;
        }
        return p1Pos + offsets[0];
    }

    private static void KeepPlayerOneSushiSingletons()
    {
        if (_p1Sushi == null || _p2Sushi == null)
            return;
        try
        {
            if (SceneLoaderManagedLocalSingleton<JungleSushiBarSceneManager>.hasInstance)
            {
                var mgr = SceneLoaderManagedLocalSingleton<JungleSushiBarSceneManager>.instance;
                if (mgr.playerController != null && mgr.playerController.Ptr() == _p2Sushi.Ptr())
                    mgr.playerController = _p1Sushi;
            }
        }
        catch { }
    }

    private static void DriveJungleSushi()
    {
        var sm = _p2Sushi.DaveStateMachine;

        // Keep carrying visuals & skewer cooling timer updated while P2 carries food.
        if (_p2Sushi.IsCarrying())
            try { _p2Sushi.UpdateServing(); } catch { }

        // Advance P2's own stamina / speed multiplier without touching P1's actionInfoUI.
        var moveVal = _p2Sushi.daveMoveValue;
        var isTired = false;
        if (moveVal != null)
        {
            moveVal.Update(Time.deltaTime);
            sm.SetCustomizedSpeedRate(moveVal.speedMultiplier);
            isTired = moveVal.moveType == DaveMoveData.MoveType.Tired;
        }

        if (sm.IsPlayingCustomAnimation)
            return;

        // Trash carried food if P2 holds Back >= 0.35s.
        if (_p2Sushi.IsCarrying() && _p2Sushi.CarryingOrder.CanTrash)
        {
            if (P2Keys.HeldSeconds(P2Keys.Action.Back) >= 0.35f)
            {
                if (!_sushiTrashConsumed)
                {
                    _sushiTrashConsumed = true;
                    _p2Sushi.CarryingOrder = null;
                    try { SoundConfigManager.GetSound("FoodDump")?.PlaySound(); } catch { }
                }
            }
            else
            {
                _sushiTrashConsumed = false;
            }
        }
        else
        {
            _sushiTrashConsumed = false;
        }

        // Co-op restaurant actions (monkey whack, grill fan, pickup, serve) on Interact / Ok.
        if (P2Keys.Pressed(P2Keys.Action.Interact) || P2Keys.Pressed(P2Keys.Action.Ok))
        {
            if (TryJungleSushiAction())
                return;
        }

        var move = P2Keys.Move;
        var threshold = moveVal?.moveData != null ? moveVal.moveData.moveThreshold : 0.1f;
        var hasMove = move.magnitude >= threshold;
        var isDash = hasMove && P2Keys.Held(P2Keys.Action.Dash);

        if (moveVal != null && moveVal.input != null)
        {
            moveVal.input.moveInput = hasMove ? move : Vector2.zero;
            moveVal.input.isDash = isDash;
            moveVal.input.isCrawl = false;
        }

        sm.SetDirectionInput(hasMove ? move : Vector2.zero, isDash, isTired);
    }

    private static bool TryJungleSushiAction()
    {
        if (_p2Sushi == null || _p2Sushi.DaveStateMachine == null)
            return false;
        var state = SushiBarContext.Operation.NowState;
        if (state != SushiBarContext.State.Open && state != SushiBarContext.State.Close)
            return false;

        var pos = _p2Sushi.transform.position;

        // 1. If carrying an order, try serving a nearby matching customer.
        if (_p2Sushi.IsCarrying())
        {
            var order = _p2Sushi.CarryingOrder;
            JungleSushiBarCustomer bestCust = null;
            var bestSqr = 2.4f * 2.4f;
            foreach (var cust in Object.FindObjectsByType<JungleSushiBarCustomer>(FindObjectsSortMode.None))
            {
                if (cust == null || !cust.gameObject.activeInHierarchy || !cust.IsServeableOrder)
                    continue;
                var canServe = order.CurrentJungleOrderType == JungleOrderType.Meal
                    ? cust.CanServeMeal(order.OrderID)
                    : order.CurrentJungleOrderType == JungleOrderType.Skewer && cust.CanServeSkewer();
                if (!canServe)
                    continue;
                var sqr = (cust.transform.position - pos).sqrMagnitude;
                if (sqr < bestSqr)
                {
                    bestSqr = sqr;
                    bestCust = cust;
                }
            }
            if (bestCust != null)
            {
                try
                {
                    bestCust.SetEnableInteraction(false);
                    bestCust.Serve(order);
                    DREventTriggerManager.StaffDaveBehaviourEventTrigger(StaffDaveBehaviourEventType.Served, order.OrderID);
                    _p2Sushi.CarryingOrder = null;
                    return true;
                }
                catch { }
            }
            return false;
        }

        // 2. Whack nearby thieving monkey.
        JungleSushiBarMonkey bestMonkey = null;
        var monkeySqr = 2.4f * 2.4f;
        foreach (var m in Object.FindObjectsByType<JungleSushiBarMonkey>(FindObjectsSortMode.None))
        {
            if (m == null || !m.IsActiveMonkey || !m.CanInteract(_p2Sushi))
                continue;
            var sqr = (m.Position - pos).sqrMagnitude;
            if (sqr < monkeySqr)
            {
                monkeySqr = sqr;
                bestMonkey = m;
            }
        }
        if (bestMonkey != null)
        {
            try
            {
                bestMonkey.LockMonkeyState(true);
                _p2Sushi.PlayCustomAnimationState(_p2Sushi.GetHitMonkeyAnimation());
                _p2Sushi.AddCustomAnimationEvent(0.16f, () =>
                {
                    if (bestMonkey != null)
                    {
                        bestMonkey.LockMonkeyState(false);
                        bestMonkey.Interact(_p2Sushi);
                    }
                });
                _p2Sushi.PlayMonkeyHitSound();
                return true;
            }
            catch { }
        }

        // 3. Interact with nearby grill (clear burnt / pick up ready skewer / fan cooking skewer).
        JungleSushiBarGrillWorkplace bestGrill = null;
        var grillSqr = 2.2f * 2.2f;
        foreach (var g in Object.FindObjectsByType<JungleSushiBarGrillWorkplace>(FindObjectsSortMode.None))
        {
            if (g == null || !g.gameObject.activeInHierarchy || g.GrillOrderData == null)
                continue;
            var sqr = (g.Position - pos).sqrMagnitude;
            if (sqr < grillSqr)
            {
                grillSqr = sqr;
                bestGrill = g;
            }
        }
        if (bestGrill != null)
        {
            try
            {
                var order = bestGrill.GrillOrderData;
                if (order.IsBurnt)
                {
                    bestGrill.Interact(_p2Sushi);
                    return true;
                }
                if (order.CanPickup)
                {
                    order.Pickup();
                    _p2Sushi.CarryingOrder = new JungleCarryOrder(order, _p2Sushi);
                    bestGrill.RemoveGrillOrder();
                    SoundManager.PlaySound(SoundConfigManager.foodRandomReceiveSounds, SoundPlayOptions.SameClipPlayType.StopAndPlay);
                    return true;
                }
                if (Singleton<ContentsUnlockManager>.hasInstance &&
                    Singleton<ContentsUnlockManager>.Instance.IsUnlock(ContentsList.JDLC_GrillFan))
                {
                    _p2Sushi.PlayCustomAnimationState(_p2Sushi.GetFanningAnimation());
                    _p2Sushi.AddCustomAnimationEvent(0.5f, () =>
                    {
                        if (bestGrill != null && bestGrill.IsSkewerNotReady() && !bestGrill.IsSkewerBurnt())
                            bestGrill.Interact(_p2Sushi);
                    });
                    _p2Sushi.PlayFanGrillSound();
                    return true;
                }
            }
            catch { }
        }

        // 4. Pick up ready skewer from GrillPickup workplace.
        foreach (var gp in Object.FindObjectsByType<JungleSushiBarGrillPickupWorkplace>(FindObjectsSortMode.None))
        {
            if (gp == null || !gp.gameObject.activeInHierarchy || !gp.HasAnyGrillOrderData())
                continue;
            if ((gp.Position - pos).sqrMagnitude < 2.2f * 2.2f)
            {
                try
                {
                    var skewer = gp.PopOrder();
                    if (skewer != null)
                    {
                        skewer.Pickup();
                        _p2Sushi.CarryingOrder = new JungleCarryOrder(skewer, _p2Sushi);
                        SoundManager.PlaySound(SoundConfigManager.foodRandomReceiveSounds, SoundPlayOptions.SameClipPlayType.StopAndPlay);
                        return true;
                    }
                }
                catch { }
            }
        }

        // 5. Pick up ready meal from Kitchen workplace.
        if (SceneLoaderManagedLocalSingleton<JungleSushiBarSceneManager>.hasInstance)
        {
            var kitchen = SceneLoaderManagedLocalSingleton<JungleSushiBarSceneManager>.instance.KitchenManager;
            if (kitchen != null)
            {
                foreach (var wp in Object.FindObjectsByType<JungleSushiBarWorkplace>(FindObjectsSortMode.None))
                {
                    if (wp == null || !wp.gameObject.activeInHierarchy || wp.Workplace != JungleSushiBarWorkplace.WorkplaceType.Kitchen)
                        continue;
                    if ((wp.Position - pos).sqrMagnitude < 2.4f * 2.4f)
                    {
                        try
                        {
                            var meal = kitchen.GetReadyMenu();
                            if (meal != null)
                            {
                                _p2Sushi.CarryingOrder = new JungleCarryOrder(meal, _p2Sushi);
                                SoundManager.PlaySound(SoundConfigManager.foodRandomReceiveSounds, SoundPlayOptions.SameClipPlayType.StopAndPlay);
                                return true;
                            }
                        }
                        catch { }
                        break;
                    }
                }
            }
        }

        return false;
    }

    // =========================================================================
    // Part 3: Jungle Underwater Dive Fixes (DR_Jungle_Lake, DR_Jungle_Lake_Mahoni)
    // =========================================================================

    private static void TickJungleDive(PlayerCharacter p1, PlayerCharacter p2)
    {
        // Clean up temporary Mahoni net anchor as soon as P2 breaks free.
        if (_mahoniNetAnchor != null && !P2Grab.Held)
            ClearMahoniNetAnchor();

        // 1. MetaGun isolation: disable & destroy any InGameMetaGunSystem cloned onto P2,
        //    along with any duplicate MetagunFloatingUI it spawned.
        var p2Ptr = p2.Ptr();
        if (_lastMetaGunCheckedP2 != p2Ptr)
        {
            IsolateP2MetaGun(p1, p2);
            _lastMetaGunCheckedP2 = p2Ptr;
        }
        else
        {
            // Cheap guard in case an InGameMetaGunSystem was added lazily.
            var stray = p2.GetComponent<InGameMetaGunSystem>();
            if (stray != null)
                IsolateP2MetaGun(p1, p2);
        }

        // 2. Hazard Shield & Sunang Emitter sync from P1 onto P2.
        SyncHazardShieldAndEmitter(p1, p2);
    }

    private static void IsolateP2MetaGun(PlayerCharacter p1, PlayerCharacter p2)
    {
        try
        {
            var p1MetaGun = p1.GetComponentInChildren<InGameMetaGunSystem>(true);
            var p1UiPtr = p1MetaGun?.floatingUI != null ? p1MetaGun.floatingUI.Ptr() : IntPtr.Zero;
            var removedAny = false;

            var p2MetaGuns = p2.GetComponentsInChildren<InGameMetaGunSystem>(true);
            for (var i = 0; i < p2MetaGuns.Length; i++)
            {
                var mg = p2MetaGuns[i];
                if (mg == null)
                    continue;
                removedAny = true;
                try { mg.StopAllCoroutines(); } catch { }
                try { p1.RemoveHandler(mg); } catch { }

                // Destroy any duplicate MetagunFloatingUI spawned by P2's clone.
                if (mg.floatingUI != null && mg.floatingUI.Ptr() != p1UiPtr)
                {
                    try { Object.Destroy(mg.floatingUI.gameObject); } catch { }
                    mg.floatingUI = null;
                }

                // Clear Addressables handle list before Destroy so OnDestroy never releases P1's bullets.
                try { mg._bulletPreloadHandles?.Clear(); } catch { }
                mg.enabled = false;
                Object.Destroy(mg);
            }

            // Restore P1's GunWeaponHandler.inGameMetaGunSystem if P2's InitRoutine overwrote it.
            if (p1MetaGun != null)
            {
                var p1Inv = p1.GetComponent<InstanceItemInventory>();
                if (p1Inv != null && p1Inv.gunHandler != null && p1Inv.gunHandler.inGameMetaGunSystem != p1MetaGun)
                    p1Inv.gunHandler.inGameMetaGunSystem = p1MetaGun;
            }

            // Also clean up any stray duplicate MetagunFloatingUI in the scene.
            if (removedAny)
            {
                var allUis = Object.FindObjectsByType<MetagunFloatingUI>(FindObjectsSortMode.None);
                if (allUis.Length > 1 && p1UiPtr != IntPtr.Zero)
                {
                    for (var i = 0; i < allUis.Length; i++)
                    {
                        var ui = allUis[i];
                        if (ui != null && ui.Ptr() != p1UiPtr)
                            try { Object.Destroy(ui.gameObject); } catch { }
                    }
                }
                Plugin.Logger.LogInfo("Jungle dive co-op: isolated P2 InGameMetaGunSystem and cleaned duplicate UI");
            }
        }
        catch (Exception e)
        {
            Plugin.Logger.LogWarning($"Jungle dive MetaGun isolation: {e.Message}");
        }
    }

    private static void SyncHazardShieldAndEmitter(PlayerCharacter p1, PlayerCharacter p2)
    {
        try
        {
            if (p1.isShieldInited)
            {
                if (p2.HazardShieldLevel != p1.HazardShieldLevel)
                    p2.HazardShieldLevel = p1.HazardShieldLevel;
                if (!Mathf.Approximately(p2.HazardShieldMaxHP, p1.HazardShieldMaxHP))
                    p2.HazardShieldMaxHP = p1.HazardShieldMaxHP;

                if (!p2.isShieldInited)
                {
                    if (p2.HazardShieldHpRp != null && p1.HazardShieldHpRp != null)
                        p2.HazardShieldHpRp.Value = p1.HazardShieldHpRp.Value;
                    p2.isShieldInited = true;
                }
            }

            if (p2.EmitterLevel != p1.EmitterLevel)
                p2.EmitterLevel = p1.EmitterLevel;

            if (p1.EmitterAbility != null && p2.EmitterAbility != null &&
                p2.EmitterAbility.Count != p1.EmitterAbility.Count)
            {
                p2.EmitterAbility.Clear();
                for (var i = 0; i < p1.EmitterAbility.Count; i++)
                    p2.EmitterAbility.Add(p1.EmitterAbility[i]);
            }
        }
        catch { }
    }

    internal static void BeginMahoniNetOnP2(MahoniMermanNetBullet bullet, PlayerCharacter p2)
    {
        if (!P2Grab.Enabled || NoSharkGrab.TestOff || p2 == null || p2.IsDead())
            return;
        try
        {
            ClearMahoniNetAnchor();
            var duration = bullet != null ? Mathf.Clamp(bullet._qteAutoReleaseTime, 1.5f, 5f) : 3f;
            var anchor = new GameObject("MahoniNetP2Anchor");
            anchor.transform.position = p2.transform.position;
            if (bullet != null && bullet._netOverlayPrefab != null)
            {
                var overlay = Object.Instantiate(bullet._netOverlayPrefab, anchor.transform);
                overlay.transform.localPosition = Vector3.zero;
            }
            _mahoniNetAnchor = anchor;
            Object.Destroy(anchor, duration);
            P2Grab.TryBegin(anchor.transform, "MahoniMermanNet");
            Plugin.Logger.LogInfo("Jungle dive co-op: redirected MahoniMermanNetBullet hit to Player 2 (P1 unaffected)");
        }
        catch (Exception e)
        {
            Plugin.Logger.LogWarning($"Jungle dive Mahoni net redirect: {e.Message}");
        }
    }

    private static void ClearMahoniNetAnchor()
    {
        if (_mahoniNetAnchor == null)
            return;
        try { Object.Destroy(_mahoniNetAnchor); } catch { }
        _mahoniNetAnchor = null;
    }

    // =========================================================================
    // Visuals, Floating "P2" Label & Cleanup Helpers
    // =========================================================================

    private static void ApplyPurpleSpineVisuals(GameObject root)
    {
        if (root == null)
            return;

        // 1. Tint Spine SkeletonRenderer (covers both SkeletonMecanim and SkeletonAnimation)
        //    and clone + tint materials via CustomMaterialOverride so P1's shared material is untouched.
        var skeletons = root.GetComponentsInChildren<SkeletonRenderer>(true);
        for (var i = 0; i < skeletons.Length; i++)
        {
            var sr = skeletons[i];
            if (sr == null)
                continue;

            try
            {
                sr.Skeleton?.SetColor(P2Tint);
            }
            catch { }

            try
            {
                if (sr.CustomMaterialOverride != null && sr.CustomMaterialOverride.Count > 0)
                {
                    var keys = new List<Material>(sr.CustomMaterialOverride.Keys);
                    for (var k = 0; k < keys.Count; k++)
                    {
                        var key = keys[k];
                        var existing = sr.CustomMaterialOverride[key];
                        if (existing != null)
                        {
                            var cloned = new Material(existing);
                            TintMaterial(cloned);
                            sr.CustomMaterialOverride[key] = cloned;
                            _ownedMaterials.Add(cloned);
                        }
                    }
                }

                if (sr.skeletonDataAsset != null && sr.skeletonDataAsset.atlasAssets != null)
                {
                    var atlases = sr.skeletonDataAsset.atlasAssets;
                    for (var a = 0; a < atlases.Length; a++)
                    {
                        var primary = atlases[a]?.PrimaryMaterial;
                        if (primary == null)
                            continue;
                        if (sr.CustomMaterialOverride != null && !sr.CustomMaterialOverride.ContainsKey(primary))
                        {
                            var cloned = new Material(primary);
                            TintMaterial(cloned);
                            sr.CustomMaterialOverride[primary] = cloned;
                            _ownedMaterials.Add(cloned);
                        }
                    }
                }
            }
            catch { }
        }

        // 2. Fallback: clone & tint any non-Spine MeshRenderer materials as well.
        var meshes = root.GetComponentsInChildren<MeshRenderer>(true);
        for (var i = 0; i < meshes.Length; i++)
        {
            var mr = meshes[i];
            if (mr == null || mr.GetComponent<SkeletonRenderer>() != null)
                continue;
            try
            {
                var mat = mr.material;
                if (mat != null)
                    TintMaterial(mat);
            }
            catch { }
        }

        // 3. Tint any child SpriteRenderers (e.g. tools/accessories, excluding food icons).
        var sprites = root.GetComponentsInChildren<SpriteRenderer>(true);
        for (var i = 0; i < sprites.Length; i++)
        {
            var sp = sprites[i];
            if (sp == null)
                continue;
            if (_p2Sushi != null && (sp == _p2Sushi.sideServingImage || sp == _p2Sushi.frontServingImage))
                continue;
            sp.color *= P2Tint;
        }
    }

    private static void TintMaterial(Material mat)
    {
        if (mat == null)
            return;
        if (mat.HasProperty("_Color"))
            mat.SetColor("_Color", P2Tint);
        if (mat.HasProperty("_Tint"))
            mat.SetColor("_Tint", P2Tint);
    }

    private static void RefreshSpineColor(GameObject root)
    {
        if (root == null)
            return;
        try
        {
            var skeletons = root.GetComponentsInChildren<SkeletonRenderer>(true);
            for (var i = 0; i < skeletons.Length; i++)
            {
                var skel = skeletons[i]?.Skeleton;
                if (skel != null)
                    skel.SetColor(P2Tint);
            }
        }
        catch { }
    }

    internal static void Draw()
    {
        if (!Active || StoryCoop.InStory)
            return;

        Transform anchor = null;
        Transform root = null;
        if (_p2Village != null && _p2Village.gameObject.activeInHierarchy)
        {
            if (_p2Village.MeshRenderer != null && !_p2Village.MeshRenderer.enabled)
                return;
            anchor = _p2Village.UIAnchor;
            root = _p2Village.transform;
        }
        else if (_p2Sushi != null && _p2Sushi.gameObject.activeInHierarchy)
        {
            anchor = _p2Sushi.uiAnchor;
            root = _p2Sushi.transform;
        }

        if (root == null)
            return;

        var cam = Camera.main;
        if (cam == null)
            return;

        var worldPos = anchor != null
            ? anchor.position + Vector3.up * 0.35f
            : root.position + Vector3.up * 2.1f;

        var sp = cam.WorldToScreenPoint(worldPos);
        if (sp.z <= 0f)
            return;

        _labelStyle ??= new GUIStyle(GUI.skin.label)
        {
            alignment = TextAnchor.MiddleCenter,
            fontSize = 15,
            fontStyle = FontStyle.Bold,
            richText = true,
        };

        const float w = 38f;
        const float h = 22f;
        var x = sp.x - w * 0.5f;
        var y = Screen.height - sp.y - h - 6f;

        var oldColor = GUI.color;
        GUI.color = new Color(0.14f, 0.08f, 0.24f, 0.82f);
        GUI.DrawTexture(new Rect(x - 2f, y - 1f, w + 4f, h + 2f), Texture2D.whiteTexture);
        GUI.color = Color.white;
        GUI.Label(new Rect(x, y, w, h), "<color=#D6AEFF>P2</color>", _labelStyle);
        GUI.color = oldColor;
    }

    private static void SanitizeTagAndLayer(GameObject root)
    {
        var playerLayer = LayerMask.NameToLayer("Player");
        var transforms = root.GetComponentsInChildren<Transform>(true);
        for (var i = 0; i < transforms.Length; i++)
        {
            var go = transforms[i]?.gameObject;
            if (go == null)
                continue;
            if (go.CompareTag("Player"))
                go.tag = "Untagged";
            if (playerLayer >= 0 && go.layer == playerLayer)
                go.layer = 0;
        }
    }

    private static void DestroyAllImmediate<T>(GameObject root) where T : Component
    {
        var comps = root.GetComponentsInChildren<T>(true);
        for (var i = 0; i < comps.Length; i++)
        {
            if (comps[i] != null)
                Object.DestroyImmediate(comps[i]);
        }
    }

    private static bool IsSingletonBehaviour(Type t)
    {
        while (t != null && t != typeof(MonoBehaviour) && t != typeof(object))
        {
            if (t.IsGenericType)
            {
                var def = t.GetGenericTypeDefinition();
                if (def == typeof(LocalMonoSingleton<>) ||
                    def == typeof(SceneLoaderManagedLocalSingleton<>) ||
                    def == typeof(Singleton<>))
                    return true;
            }
            t = t.BaseType;
        }
        return false;
    }

    private static void DestroyAllSingletonsImmediate(GameObject root)
    {
        var behaviours = root.GetComponentsInChildren<MonoBehaviour>(true);
        for (var i = 0; i < behaviours.Length; i++)
        {
            var mb = behaviours[i];
            if (mb == null)
                continue;
            var t = mb.GetType();
            if (!IsSingletonBehaviour(t))
                continue;
            var goName = mb.gameObject.name;
            Object.DestroyImmediate(mb);
            Plugin.Logger.LogInfo($"Jungle co-op: stripped singleton component {t.Name} from cloned '{goName}'");
        }
    }

    private static void IgnoreCollisions3D(GameObject a, GameObject b)
    {
        if (a == null || b == null)
            return;
        try
        {
            var colsA = a.GetComponentsInChildren<Collider>(true);
            var colsB = b.GetComponentsInChildren<Collider>(true);
            for (var i = 0; i < colsA.Length; i++)
            {
                if (colsA[i] == null) continue;
                for (var j = 0; j < colsB.Length; j++)
                {
                    if (colsB[j] == null) continue;
                    Physics.IgnoreCollision(colsA[i], colsB[j], true);
                }
            }
        }
        catch { }
    }

    internal static void Despawn(string why)
    {
        if (_p2Village != null)
        {
            try
            {
                UnregisterVillageInput(_p2Village);
                Object.Destroy(_p2Village.gameObject);
            }
            catch { }
            _p2Village = null;
            _p2VillageMove = null;
            _p2CommandInteractable = null;
            Plugin.Logger.LogInfo($"Jungle surface co-op: Player 2 removed ({why})");
        }

        if (_p2Sushi != null)
        {
            try { Object.Destroy(_p2Sushi.gameObject); } catch { }
            _p2Sushi = null;
            Plugin.Logger.LogInfo($"Jungle sushi co-op: Player 2 removed ({why})");
        }

        for (var i = 0; i < _ownedMaterials.Count; i++)
        {
            if (_ownedMaterials[i] != null)
                try { Object.Destroy(_ownedMaterials[i]); } catch { }
        }
        _ownedMaterials.Clear();
    }

    internal static IEnumerator EmptyCoroutine()
    {
        yield break;
    }
}

// Prevent P2's JVillageDaveController.InitRoutine from overwriting P1's EmojiPanel,
// JungleWorldIndicatorPanel, JungleTimeController hooks, or DREventManager listeners.
// (JVillageDaveController : DaveController : MonoBehaviour — not generic-based.)
[HarmonyPatch(typeof(JVillageDaveController), nameof(JVillageDaveController.InitRoutine))]
internal static class JungleVillageP2InitRoutinePatch
{
    private static bool Prefix(JVillageDaveController __instance, ref IEnumerator __result)
    {
        if (!JungleCoop.IsPlayer2Village(__instance))
            return true;
        __result = JungleCoop.EmptyCoroutine();
        return false;
    }
}

// Prevent P2's JVillageDaveController from clobbering P1's global IsRidable UIContext key.
[HarmonyPatch(typeof(JVillageDaveController), nameof(JVillageDaveController.RefreshRidable))]
internal static class JungleVillageP2RefreshRidablePatch
{
    private static bool Prefix(JVillageDaveController __instance) =>
        !JungleCoop.IsPlayer2Village(__instance);
}

// Prevent P2's appearance changes from overriding P1's global CursorManager cursor.
[HarmonyPatch(typeof(JVillageDaveController), nameof(JVillageDaveController.OnAppearanceStateChanged))]
internal static class JungleVillageP2AppearanceCursorPatch
{
    private static bool Prefix(JVillageDaveController __instance) =>
        !JungleCoop.IsPlayer2Village(__instance);
}

// MahoniMermanNetBullet collides on layer "Player" and always attaches a ProjectileQTEProxy
// to InGameManager.Instance.playerCharacter (P1). When the net hits Player 2 instead, consume
// the bullet and redirect the entangle to P2Grab without locking or grabbing Player 1.
// (MahoniMermanNetBullet : GunBullet : DRMonoBehaviour : MonoBehaviour — not generic-based.)
[HarmonyPatch(typeof(MahoniMermanNetBullet), nameof(MahoniMermanNetBullet.OnTriggerEnter2D))]
internal static class MahoniMermanNetBulletP2Patch
{
    private static bool Prefix(MahoniMermanNetBullet __instance, Collider2D other)
    {
        try
        {
            var p2 = SecondDiver.Player2;
            if (p2 == null || other == null || __instance == null)
                return true;
            if (other.transform.Ptr() != p2.transform.Ptr() && !other.transform.IsChildOf(p2.transform))
                return true;

            if (!__instance._qteApplied && __instance.m_State == GunBullet.State.Shoot)
            {
                __instance._qteApplied = true;
                __instance.m_Damager?.DisableDamage();
                JungleCoop.BeginMahoniNetOnP2(__instance, p2);
                __instance.Destroy();
            }
            return false;
        }
        catch (Exception e)
        {
            Plugin.Logger.LogWarning($"MahoniMermanNetBulletP2Patch: {e.Message}");
            return true;
        }
    }
}

// Safety guard: if a ProjectileQTEProxy is ever activated during a Player 2 turn,
// prevent it from attaching a QTE proxy onto Player 1.
// (ProjectileQTEProxy : WaveAttackAIBehaviour : DRMonoBehaviour : MonoBehaviour — not generic-based.)
[HarmonyPatch(typeof(ProjectileQTEProxy), nameof(ProjectileQTEProxy.Activate))]
internal static class ProjectileQTEProxyP2GuardPatch
{
    private static bool Prefix(ProjectileQTEProxy __instance)
    {
        if (!SecondDiver.InPlayer2Turn)
            return true;
        if (__instance != null)
            try { Object.Destroy(__instance.gameObject); } catch { }
        return false;
    }
}
