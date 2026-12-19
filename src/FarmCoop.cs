using System;
using Farm;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace DaveTheDiverCoop;

// Problem: The farm (FarmCore / FarmPlayerPresenter / FarmPlayerView) was
// single-player only — Player 2 did not spawn and could not help tend crops.
//
// Fix: When Player 2 is joined in the Farm scene, spawn a second purple
// FarmPlayerView + FarmPlayerPresenter attached to FarmCore. Player 2 walks,
// dashes, aims its own purple tile marker, switches tools/items, and runs
// FarmCore.GetCurrentPlayerPossibleAction() during "player 2's turn"
// (temporarily swapping FarmCore.m_PlayerPresenter to P2) so watering, sowing,
// fertilizing, harvesting, weeding, refilling water, petting chickens and
// collecting eggs all work natively for both players at the same time.
internal static class FarmCoop
{
    private static readonly Color Tint = new(0.78f, 0.62f, 1f, 1f);

    private static FarmCore _core;
    private static FarmPlayerPresenter _p1, _p2;
    private static FarmPlayerView _p2View;
    private static string _scene = string.Empty;
    private static float _nextSearch;
    private static bool _failed;
    private static int _turnDepth;

    internal static bool Active => _p2 != null && _p2View != null;
    internal static bool InFarm => _core != null || SceneManager.GetActiveScene().name == "DR_Farm";
    internal static bool CanDrive => Active && _p1?.m_PlayerView?.Handler != null && _p1.m_PlayerView.Handler.enabled && !StoryCoop.InStory;
    internal static FarmPlayerPresenter Player2 => _p2;
    internal static FarmPlayerView Player2View => _p2View;
    internal static bool InPlayer2Turn => _turnDepth > 0;

    internal static bool IsPlayer2View(FarmPlayerView v) => v != null && _p2View != null && v.Ptr() == _p2View.Ptr();

    internal static void Tick()
    {
        try
        {
            var scene = SceneManager.GetActiveScene().name;
            if (scene != _scene)
            {
                _scene = scene;
                Despawn("scene changed");
                _core = null;
                _p1 = null;
                _failed = false;
            }
            if (!P2Keys.Joined)
            {
                if (_p2View != null)
                    Despawn("player 2 left");
                return;
            }
            if (_core == null || _p1 == null)
            {
                if (Time.realtimeSinceStartup < _nextSearch)
                    return;
                _nextSearch = Time.realtimeSinceStartup + 0.5f;
                if (!Singleton<FarmCore>.hasInstance)
                    return;
                _core = Singleton<FarmCore>.Instance;
                _p1 = _core?.m_PlayerPresenter;
                if (_core == null || _p1 == null || !_p1.Initialized || _p1.m_PlayerView == null)
                {
                    _core = null;
                    _p1 = null;
                    return;
                }
                Plugin.Logger.LogInfo($"Farm co-op: found FarmCore and Player 1 in scene {scene}");
            }
            if (_p2View == null && !_failed)
                Spawn();
            if (_p2 == null || _p2View == null)
                return;
            // Don't drive P2 while a story/dialogue/shop UI has disabled P1's handler.
            var p1Enabled = _p1.m_PlayerView != null && _p1.m_PlayerView.Handler != null && _p1.m_PlayerView.Handler.enabled;
            if (!p1Enabled || StoryCoop.InStory)
            {
                _p2.StopMove();
                return;
            }
            Drive();
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"Farm co-op: {exception.Message}");
            _failed = true;
        }
    }

    private static void Spawn()
    {
        try
        {
            var srcView = _p1.m_PlayerView;
            var copyObj = Object.Instantiate(srcView.gameObject, srcView.transform.parent);
            copyObj.name = srcView.name + " (Player 2)";
            var srcPos = srcView.transform.position;
            var spawnPos = srcPos;
            foreach (var off in new[] { new Vector3(-1f, 0f, 0f), new Vector3(1f, 0f, 0f), new Vector3(0f, 0f, -1f), new Vector3(0f, 0f, 1f) })
            {
                var cand = srcPos + off;
                var cell = FarmCellModel.ToCell(cand);
                if (_core.Map != null && _core.Map.IsWalkableCell((int)cell.x, (int)cell.y))
                {
                    spawnPos = cand;
                    break;
                }
            }
            copyObj.transform.position = spawnPos;
            _p2View = copyObj.GetComponent<FarmPlayerView>();
            if (_p2View == null)
            {
                Object.Destroy(copyObj);
                _failed = true;
                return;
            }

            // Never let Unity's single-player Handler_Dave drive P2's farm Dave.
            if (_p2View.Handler != null)
                _p2View.Handler.enabled = false;

            _p2 = new FarmPlayerPresenter
            {
                m_Core = _core,
                m_PlayerView = _p2View,
                Initialized = true,
            };
            _p2View.Setup(_p2);
            _p2View.SetHandler(false);

            // Tint P2 and P2's cell marker purple so both players are distinct.
            foreach (var sr in copyObj.GetComponentsInChildren<SpriteRenderer>(true))
            {
                if (sr != null)
                    sr.color *= Tint;
            }
            if (_p2View.CellMarkerValidSprite != null)
                _p2View.CellMarkerValidSprite.color = new Color(0.85f, 0.55f, 1f, 0.9f);

            Plugin.Logger.LogInfo($"Farm co-op: spawned purple Player 2 at {copyObj.transform.position}");
        }
        catch (Exception exception)
        {
            _failed = true;
            Plugin.Logger.LogWarning($"Farm co-op spawn failed: {exception}");
        }
    }

    private static void Drive()
    {
        // Advance cooldown & apply P2 directional input.
        _p2.m_AccmulatedTimeForCoolTime += Time.deltaTime;
        _p2.IsDash = P2Keys.Held(P2Keys.Action.Dash);

        var move = P2Keys.Move;
        var dir = _p2.CalcDirection(move);
        _p2.m_IsUpPressed = dir == Direction.kUp || dir == Direction.kUpLeft || dir == Direction.kUpRight;
        _p2.m_IsDownPressed = dir == Direction.kDown || dir == Direction.kDownLeft || dir == Direction.kDownRight;
        _p2.m_IsLeftPressed = dir == Direction.kLeft || dir == Direction.kUpLeft || dir == Direction.kDownLeft;
        _p2.m_IsRightPressed = dir == Direction.kRight || dir == Direction.kUpRight || dir == Direction.kDownRight;

        _p2.HandleInputs();
        UpdateTargetCell();

        // Farm action (Ok or Interact): water, sow, fertilize, harvest, weed,
        // refill water at pond, pet animals, collect eggs, interact with triggers.
        if (P2Keys.Pressed(P2Keys.Action.Ok) || P2Keys.Pressed(P2Keys.Action.Interact))
            RunFarmAction();
        else if (P2Keys.Pressed(P2Keys.Action.SwitchWeapon))
            try { _core.IncreaseCurrentItemIndex(); } catch { }
        else if (P2Keys.Pressed(P2Keys.Action.SwitchItem))
            try { _core.DecreaseCurrentItemIndex(); } catch { }
    }

    // Update P2's aimed tile and purple tile marker without touching P1's
    // shared CropInfoView / FertilizerView tooltip.
    private static void UpdateTargetCell()
    {
        _p2.SetTargetCellPos();
        if (_p2.m_CurTriggerPresenter != null)
        {
            _p2View.SetTargetMarkerValidation(false);
            return;
        }
        var tx = (int)_p2.TargetCell.x;
        var ty = (int)_p2.TargetCell.y;
        var farmable = _core.Map != null && _core.Map.IsFarmableCell(tx, ty);
        _p2View.SetTargetMarkerValidation(farmable);
        _p2View.SetTargetMarkerPosition(_p2.TargetCell, null);
    }

    internal static bool RunFarmAction()
    {
        if (_core == null || _p2 == null || !_p2.IsAbleToAct())
            return false;
        var ran = false;
        BeginTurn();
        try
        {
            var action = _core.GetCurrentPlayerPossibleAction();
            if (action != null)
            {
                action.Invoke();
                ran = true;
            }
        }
        catch (Exception exception)
        {
            Plugin.Logger.LogWarning($"Farm co-op action: {exception.Message}");
        }
        finally
        {
            EndTurn();
        }
        return ran;
    }

    internal static void BeginTurn()
    {
        if (_turnDepth++ == 0 && _core != null && _p2 != null)
            _core.m_PlayerPresenter = _p2;
    }

    internal static void EndTurn()
    {
        if (--_turnDepth == 0 && _core != null && _p1 != null)
            _core.m_PlayerPresenter = _p1;
    }

    internal static void Despawn(string why)
    {
        if (_p2View == null)
        {
            _p2 = null;
            return;
        }
        try
        {
            if (_core != null && _p1 != null && _core.m_PlayerPresenter == _p2)
                _core.m_PlayerPresenter = _p1;
            Object.Destroy(_p2View.gameObject);
        }
        catch { }
        _p2View = null;
        _p2 = null;
        _turnDepth = 0;
        Plugin.Logger.LogInfo($"Farm co-op: Player 2 removed ({why})");
    }
}

// Don't release the Addressables handle for "Farm_PlayerView" when destroying
// our cloned Player 2 view (only Player 1's view acquired the handle).
[HarmonyPatch(typeof(FarmPlayerView), nameof(FarmPlayerView.OnDestroy))]
internal static class FarmPlayerViewDestroyPatch
{
    private static bool Prefix(FarmPlayerView __instance) => !FarmCoop.IsPlayer2View(__instance);
}
