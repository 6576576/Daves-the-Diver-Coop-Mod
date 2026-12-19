using System;
using Il2CppInterop.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DaveTheDiverCoop;

// On the boat (DR_Lobby) and other walk-around scenes outside dives, sushi bar,
// farm, and Jungle surface:
//  - In DR_Lobby (when LobbyPlayer exists): spawns an independently driven,
//    purple-tinted Player 2 clone with its own Animator. Player 2 walks/sprints
//    left & right freely, plays its own walk/idle/thumbs-up/diving animations,
//    can interact with nearby boat stations/triggers, and is strictly clamped
//    inside the boat deck bounds (m_MoveArea) so neither P2 walking nor P1
//    moving to the boat edges can ever place P2 outside the boat.
//  - In other fallback walk-around scenes (e.g. Sea People Village): shows a
//    purple copy standing next to Dave (clamped to valid bounds when known).
internal static class BoatDiver
{
    private static GameObject _copy;
    private static Transform _source;
    private static LobbyPlayer _p1Lobby;
    private static Animator _p2Anim;
    private static SpriteRenderer _p2MainRenderer;
    private static bool _freeMode;
    private static bool _p2FlipX;
    private static bool _p2WasMoving;
    private static bool _p2DivingSent;
    private static bool _p2HoldingDive;
    private static float _deckMinX;
    private static float _deckMaxX;
    private static bool _hasDeckBounds;
    private static string _scene = string.Empty;
    private static float _nextSearch;
    private static int _logs;

    private static Component[] _from, _to;

    internal static bool Active => _copy != null && _copy.activeInHierarchy;
    internal static bool FreeMode => _freeMode && Active;
    internal static Transform Player2Transform => _copy != null ? _copy.transform : null;
    internal static Transform Player1Transform => _source;
    internal static bool HasDeckBounds => _hasDeckBounds;
    internal static float DeckMinX => _deckMinX;
    internal static float DeckMaxX => _deckMaxX;

    internal static string DriveBlockReason
    {
        get
        {
            if (!_freeMode) return "notFreeMode";
            if (_copy == null || !_copy.activeInHierarchy) return "noCopy";
            if (_p1Lobby == null) return "noLobbyPlayer";
            if (StoryCoop.InStory) return "inStory";
            if (!_p1Lobby.m_Movable) return $"p1NotMovable(state={_p1Lobby.CurrentState})";
            if (_p1Lobby.CurrentState == LobbyPlayer.LobbyPlayerState.EnterBoat ||
                _p1Lobby.CurrentState == LobbyPlayer.LobbyPlayerState.InBoat ||
                _p1Lobby.CurrentState == LobbyPlayer.LobbyPlayerState.Diving)
                return $"p1State={_p1Lobby.CurrentState}";
            return "ok";
        }
    }

    internal static bool CanDriveBoat
    {
        get
        {
            if (!_freeMode || _copy == null || _p1Lobby == null || !_copy.activeInHierarchy)
                return false;
            if (StoryCoop.InStory)
                return false;
            return _p1Lobby.m_Movable &&
                   _p1Lobby.CurrentState != LobbyPlayer.LobbyPlayerState.EnterBoat &&
                   _p1Lobby.CurrentState != LobbyPlayer.LobbyPlayerState.InBoat &&
                   _p1Lobby.CurrentState != LobbyPlayer.LobbyPlayerState.Diving;
        }
    }

    internal static void Tick()
    {
        try
        {
            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            if (scene != _scene)
            {
                _scene = scene;
                Remove("scene changed");
                _source = null;
                _p1Lobby = null;
            }
            var wanted = P2Keys.Joined && SecondDiver.Player2 == null &&
                         !SushiCoop.InRestaurant && !FarmCoop.InFarm &&
                         !JungleCoop.InJungleSurface && !JungleCoop.InJungleSushi;
            if (!wanted)
            {
                Remove(P2Keys.Joined ? "not a boat scene" : "player 2 left");
                return;
            }
            if (_copy != null && _source == null)
                Remove("Dave was reloaded");
            if (_copy != null)
            {
                if (!_source.gameObject.activeInHierarchy)
                {
                    _copy.SetActive(false);
                    return;
                }
                _copy.SetActive(true);
                if (_freeMode && _p1Lobby != null)
                {
                    UpdateDeckBounds();
                    DriveFreeBoatP2();
                }
                else
                {
                    // Fallback non-boat walk-around scenes: follow beside P1.
                    _copy.transform.position = _source.position + new Vector3(-1.1f, 0f, 0.01f);
                }
                return;
            }
            if (Time.realtimeSinceStartup < _nextSearch)
                return;
            _nextSearch = Time.realtimeSinceStartup + 0.5f;
            _source = FindWorldDave(out _p1Lobby);
            if (_source != null)
                Spawn(scene);
        }
        catch (Exception exception)
        {
            if (_logs++ < 5)
                Plugin.Logger.LogWarning($"Boat player 2: {exception.Message}");
        }
    }

    private static Transform FindWorldDave(out LobbyPlayer lobbyPlayer)
    {
        lobbyPlayer = null;
        if (Singleton<LobbyManager>.hasInstance && Singleton<LobbyManager>.Instance != null)
        {
            var lp = Singleton<LobbyManager>.Instance.lobbyPlayer;
            if (lp != null && lp.gameObject.activeInHierarchy)
            {
                lobbyPlayer = lp;
                return lp.transform;
            }
        }
        var foundLp = Object.FindFirstObjectByType<LobbyPlayer>();
        if (foundLp != null && foundLp.gameObject.activeInHierarchy)
        {
            lobbyPlayer = foundLp;
            return foundLp.transform;
        }

        var handlers = Object.FindObjectsByType<DaveCostumeSwapHandler>(FindObjectsSortMode.None);
        foreach (var handler in handlers)
        {
            if (handler == null || !handler.gameObject.activeInHierarchy)
                continue;
            var go = handler.gameObject;
            if (go.GetComponent<SpriteRenderer>() == null && go.GetComponentInChildren<SpriteRenderer>() == null)
                continue;
            if (go.GetComponentInParent<Canvas>() != null || go.GetComponent<PlayerCharacter>() != null
                || go.GetComponent<StaffDave>() != null || go.name.Contains("(Player 2)"))
                continue;
            return go.transform;
        }
        return null;
    }

    private static void ComputeDeckBounds()
    {
        _hasDeckBounds = false;
        if (_p1Lobby == null)
            return;
        var area = _p1Lobby.m_MoveArea;
        if (area.size.x > 0.25f)
        {
            // Keep P2 strictly inside the walkable deck with a small inward safety margin.
            const float inset = 0.22f;
            var min = area.min.x + inset;
            var max = area.max.x - inset;
            if (min < max)
            {
                _deckMinX = min;
                _deckMaxX = max;
                _hasDeckBounds = true;
            }
        }
        if (!_hasDeckBounds && _source != null)
        {
            _deckMinX = _source.position.x - 2.2f;
            _deckMaxX = _source.position.x + 2.2f;
            _hasDeckBounds = true;
        }
    }

    private static void UpdateDeckBounds()
    {
        if (!_hasDeckBounds)
            ComputeDeckBounds();
        if (_p1Lobby == null)
            return;
        var area = _p1Lobby.m_MoveArea;
        if (area.size.x > 0.25f)
        {
            const float inset = 0.22f;
            var min = area.min.x + inset;
            var max = area.max.x - inset;
            if (min < max)
            {
                _deckMinX = min;
                _deckMaxX = max;
                _hasDeckBounds = true;
            }
        }
    }

    private static float ClampDeckX(float x)
    {
        if (!_hasDeckBounds)
            return x;
        return Mathf.Clamp(x, _deckMinX, _deckMaxX);
    }

    private static void Spawn(string scene)
    {
        _from = _to = null;
        _p2Anim = null;
        _p2MainRenderer = null;
        _p2WasMoving = false;
        _p2DivingSent = false;
        _p2HoldingDive = false;
        _freeMode = _p1Lobby != null;
        ComputeDeckBounds();

        GameObject holder = null;
        try
        {
            holder = new GameObject("BoatP2Holder");
            holder.SetActive(false);

            _copy = Object.Instantiate(_source.gameObject, holder.transform);
            _copy.name = _source.name + " (Player 2)";

            // Strip all MonoBehaviours (LobbyPlayer, Handler_Dave, DaveCostumeSwapHandler,
            // AudioListener, mission listeners, etc.) so P2 never hijacks P1's input/singletons.
            var behaviours = _copy.GetComponentsInChildren<MonoBehaviour>(true);
            for (var i = 0; i < behaviours.Length; i++)
                if (behaviours[i] != null)
                    Object.DestroyImmediate(behaviours[i]);

            foreach (var col in _copy.GetComponentsInChildren<Collider2D>(true))
                if (col != null)
                    Object.DestroyImmediate(col);
            foreach (var rb in _copy.GetComponentsInChildren<Rigidbody2D>(true))
                if (rb != null)
                    Object.DestroyImmediate(rb);

            if (_freeMode)
            {
                _p2Anim = _copy.GetComponent<Animator>() ?? _copy.GetComponentInChildren<Animator>(true);
                if (_p2Anim != null)
                {
                    _p2Anim.applyRootMotion = false;
                    // Give P2 its own RuntimeAnimatorController instance if possible so parameters stay isolated.
                    if (_p2Anim.runtimeAnimatorController != null)
                    {
                        try { _p2Anim.runtimeAnimatorController = Object.Instantiate(_p2Anim.runtimeAnimatorController); }
                        catch { }
                    }
                }
                _p2MainRenderer = _copy.GetComponent<SpriteRenderer>() ?? _copy.GetComponentInChildren<SpriteRenderer>(true);
            }
            else
            {
                foreach (var anim in _copy.GetComponentsInChildren<Animator>(true))
                    if (anim != null)
                        Object.DestroyImmediate(anim);
            }

            // Pick a safe initial position beside P1 strictly inside the boat deck.
            var spawnPos = _source.position;
            if (_freeMode && _hasDeckBounds)
            {
                var leftCand = spawnPos.x - 1.1f;
                var rightCand = spawnPos.x + 1.1f;
                var x = leftCand >= _deckMinX ? leftCand
                    : rightCand <= _deckMaxX ? rightCand
                    : ClampDeckX(spawnPos.x);
                spawnPos = new Vector3(x, spawnPos.y, spawnPos.z + 0.01f);
            }
            else
            {
                spawnPos = new Vector3(spawnPos.x - 1.1f, spawnPos.y, spawnPos.z + 0.01f);
            }

            _copy.transform.position = spawnPos;
            _copy.transform.SetParent(_source.parent, worldPositionStays: true);
            _copy.SetActive(true);
            Object.Destroy(holder);
            holder = null;

            _p2FlipX = _p1Lobby?.m_Renderer != null && _p1Lobby.m_Renderer.flipX;
            if (_p2MainRenderer != null)
                _p2MainRenderer.flipX = _p2FlipX;

            Plugin.Logger.LogInfo(
                $"Boat player 2: spawned purple Dave next to {_source.name} in scene {scene} " +
                $"(freeMode={_freeMode}, bounds={(_hasDeckBounds ? $"[{_deckMinX:F2}..{_deckMaxX:F2}]" : "none")}, pos={spawnPos})");
        }
        catch (Exception e)
        {
            if (holder != null)
                try { Object.Destroy(holder); } catch { }
            if (_copy != null)
                try { Object.Destroy(_copy); } catch { }
            _copy = null;
            _freeMode = false;
            Plugin.Logger.LogWarning($"Boat player 2 spawn failed: {e.Message}");
        }
    }

    private static void DriveFreeBoatP2()
    {
        if (_copy == null || _p1Lobby == null)
            return;

        // Mirror boat exit / diving state transitions so P2 isn't left stranded.
        var p1State = _p1Lobby.CurrentState;
        if (p1State == LobbyPlayer.LobbyPlayerState.Diving)
        {
            if (!_p2DivingSent && _p2Anim != null)
            {
                _p2DivingSent = true;
                _p2Anim.SetBool(MetaData.k_Hash_Move, false);
                _p2Anim.SetFloat(MetaData.k_Hash_Speed, 0f);
                _p2Anim.SetTrigger(MetaData.k_Hash_Diving);
            }
            return;
        }
        _p2DivingSent = false;

        if (p1State == LobbyPlayer.LobbyPlayerState.EnterBoat || p1State == LobbyPlayer.LobbyPlayerState.InBoat)
        {
            var targetX = ClampDeckX(_source.position.x + 0.8f);
            var cur = _copy.transform.position;
            var dx = targetX - cur.x;
            var movingToCab = Mathf.Abs(dx) > 0.08f && p1State == LobbyPlayer.LobbyPlayerState.EnterBoat;
            if (movingToCab)
            {
                var step = Mathf.Sign(dx) * Mathf.Min(Mathf.Abs(dx), Mathf.Max(2f, _p1Lobby.m_MoveSpeed) * Time.deltaTime);
                _copy.transform.position = new Vector3(cur.x + step, _source.position.y, _source.position.z + 0.01f);
                _p2FlipX = dx < 0f;
            }
            else
            {
                _copy.transform.position = new Vector3(cur.x, _source.position.y, _source.position.z + 0.01f);
            }
            SetP2BoatAnim(movingToCab, movingToCab ? _p1Lobby.m_MoveSpeed : 0f);
            return;
        }

        // Keep Y synced to the boat deck floor and X strictly clamped inside the boat.
        var pos = _copy.transform.position;
        pos.y = _source.position.y;
        pos.z = _source.position.z + 0.01f;

        if (!CanDriveBoat)
        {
            pos.x = ClampDeckX(pos.x);
            _copy.transform.position = pos;
            SetP2BoatAnim(false, 0f);
            return;
        }

        // Read independent P2 horizontal input (left stick / arrow keys + optional dash).
        var moveX = P2Keys.Move.x;
        var threshold = _p1Lobby.m_MoveThreshold > 0.01f ? _p1Lobby.m_MoveThreshold : 0.2f;
        var wantMove = Mathf.Abs(moveX) > threshold;
        var baseSpeed = _p1Lobby.m_MoveSpeed > 0.1f ? _p1Lobby.m_MoveSpeed : 2f;
        var dashMult = P2Keys.Held(P2Keys.Action.Dash) ? 1.55f : 1f;
        var speed = baseSpeed * dashMult;

        if (wantMove)
        {
            _p2FlipX = moveX < 0f;
            var dir = moveX > 0f ? 1f : -1f;
            var nextX = ClampDeckX(pos.x + dir * speed * Time.deltaTime);
            var actuallyMoved = Mathf.Abs(nextX - pos.x) > 0.0005f;
            pos.x = nextX;
            _copy.transform.position = pos;
            SetP2BoatAnim(actuallyMoved, actuallyMoved ? speed : 0f);
        }
        else
        {
            pos.x = ClampDeckX(pos.x);
            _copy.transform.position = pos;
            SetP2BoatAnim(false, 0f);
        }

        // P2 boat emote (Thumbs-Up) on Item (Y / Triangle / U).
        if (P2Keys.Pressed(P2Keys.Action.Item) && _p2Anim != null)
        {
            try { _p2Anim.SetTrigger(MetaData.k_Hash_ThumbUp); } catch { }
        }

        // P2 boat interactions on Interact (X / Square / Right Shift).
        if (P2Keys.Pressed(P2Keys.Action.Interact))
            TryBoatInteract(pos);
        if (_p2HoldingDive)
        {
            if (P2Keys.Held(P2Keys.Action.Interact) &&
                Singleton<LobbyMainCanvasManager>.hasInstance &&
                Singleton<LobbyMainCanvasManager>.Instance?.lobbyStartGamePanel != null)
            {
                try { Singleton<LobbyMainCanvasManager>.Instance.lobbyStartGamePanel.HoldStartGame(); } catch { }
            }
            else
            {
                _p2HoldingDive = false;
                try { Singleton<LobbyMainCanvasManager>.Instance?.lobbyStartGamePanel?.ReleaseStartGame(); } catch { }
            }
        }
    }

    private static void SetP2BoatAnim(bool moving, float speed)
    {
        if (_p2MainRenderer != null)
            _p2MainRenderer.flipX = _p2FlipX;
        if (_p2Anim == null)
            return;
        if (_p2WasMoving != moving)
        {
            _p2WasMoving = moving;
            _p2Anim.SetBool(MetaData.k_Hash_Move, moving);
        }
        _p2Anim.SetFloat(MetaData.k_Hash_Speed, moving ? speed : 0f);
    }

    private static void TryBoatInteract(Vector3 p2Pos)
    {
        try
        {
            if (!Singleton<LobbyMainCanvasManager>.hasInstance || Singleton<LobbyMainCanvasManager>.Instance == null)
                return;
            var ui = Singleton<LobbyMainCanvasManager>.Instance;

            // 1. Check nearby active 2D triggers implementing IInteractionObject on the boat.
            var hits = Physics2D.OverlapCircleAll(p2Pos, 1.35f);
            for (var i = 0; i < hits.Length; i++)
            {
                var h = hits[i];
                if (h == null || h.transform.IsChildOf(_source))
                    continue;
                var inter = h.GetComponent<IInteractionObject>() ?? h.GetComponentInParent<IInteractionObject>();
                if (inter != null)
                {
                    inter.SuccessInteract(null);
                    Plugin.Logger.LogInfo($"Boat player 2: interacted with {h.name}");
                    return;
                }
            }

            // 2. Fallback to standard LobbyMainCanvasManager boat actions (dive / move / talk)
            //    when standing near the corresponding boat station.
            if (ui.TalkPanle != null && ui.TalkPanle.gameObject.activeInHierarchy)
            {
                ui.TalkPanle.OnTalk();
                return;
            }
            if (_hasDeckBounds && p2Pos.x >= _deckMaxX - 1.1f && ui.lobbyStartGamePanel != null)
            {
                ui.lobbyStartGamePanel.StartPressGameStart();
                _p2HoldingDive = true;
                return;
            }
            if (_hasDeckBounds && p2Pos.x <= _deckMinX + 1.1f && ui.MoveScenePanel != null)
            {
                ui.MoveScenePanel.ShowList(on: true);
                return;
            }
        }
        catch (Exception e)
        {
            Plugin.Logger.LogWarning($"Boat player 2 interact: {e.Message}");
        }
    }

    internal static void LateTick()
    {
        if (_copy == null || _source == null || !_copy.activeSelf)
            return;
        try
        {
            if (_freeMode && _p1Lobby != null)
            {
                // Independent mode: keep P2's own Animator pose & flipX, just recolor its sprites purple!
                if (_to == null || (_to.Length > 0 && _to[0] == null))
                    _to = _copy.GetComponentsInChildren(Il2CppType.Of<SpriteRenderer>(), true);

                var p1Alpha = _p1Lobby.m_Renderer != null ? _p1Lobby.m_Renderer.color.a : 1f;
                for (var i = 0; i < _to.Length; i++)
                {
                    var sr = _to[i]?.TryCast<SpriteRenderer>();
                    if (sr == null)
                        continue;
                    if (sr == _p2MainRenderer)
                        sr.flipX = _p2FlipX;
                    var col = sr.color;
                    if (!Mathf.Approximately(col.a, p1Alpha))
                        sr.color = new Color(col.r, col.g, col.b, p1Alpha);
                    var sprite = sr.sprite;
                    if (sprite != null && P2Skin.Enabled)
                    {
                        var purple = P2Skin.Recolored(sprite);
                        if (purple != null)
                            sr.sprite = purple;
                    }
                }
                return;
            }

            // Fallback non-boat walk-around scenes: mirror P1's pose & tint purple.
            if (_from != null && _from.Length > 0 && _from[0] == null)
                _from = _to = null;
            if (_from == null || _to == null)
            {
                _from = _source.GetComponentsInChildren(Il2CppType.Of<SpriteRenderer>(), true);
                _to = _copy.GetComponentsInChildren(Il2CppType.Of<SpriteRenderer>(), true);
                if (_from.Length != _to.Length)
                    Plugin.Logger.LogWarning($"Boat player 2: Dave has {_from.Length} pictures, the copy {_to.Length}");
            }
            _copy.transform.localScale = _source.localScale;

            var count = Math.Min(_from.Length, _to.Length);
            for (var i = 0; i < count; i++)
            {
                var a = _from[i]?.TryCast<SpriteRenderer>();
                var b = _to[i]?.TryCast<SpriteRenderer>();
                if (a == null || b == null)
                    continue;
                b.enabled = a.enabled;
                b.flipX = a.flipX;
                b.flipY = a.flipY;
                if (a.transform.Ptr() != _source.Ptr())
                {
                    b.transform.localPosition = a.transform.localPosition;
                    b.transform.localRotation = a.transform.localRotation;
                    b.transform.localScale = a.transform.localScale;
                }
                var sprite = a.sprite;
                if (sprite == null)
                {
                    b.sprite = null;
                    continue;
                }
                Sprite purple = null;
                if (P2Skin.Enabled)
                    purple = P2Skin.Recolored(sprite);
                b.sprite = purple ?? sprite;
            }
            var width = 1.1f;
            var first = _from.Length > 0 ? _from[0]?.TryCast<SpriteRenderer>() : null;
            if (first != null && first.bounds.size.x > 0.1f)
                width = first.bounds.size.x * 0.9f;
            _copy.transform.position = _source.position + new Vector3(-width, 0f, 0.01f);
        }
        catch (Exception exception)
        {
            _from = _to = null;
            if (_logs++ < 5)
                Plugin.Logger.LogWarning($"Boat player 2 mirror: {exception.Message}");
        }
    }

    private static void Remove(string why)
    {
        _from = _to = null;
        _p2Anim = null;
        _p2MainRenderer = null;
        _freeMode = false;
        _hasDeckBounds = false;
        _p2WasMoving = false;
        _p2DivingSent = false;
        _p2HoldingDive = false;
        if (_copy != null)
        {
            try { Object.Destroy(_copy); } catch { }
            _copy = null;
            Plugin.Logger.LogInfo($"Boat player 2: purple Dave removed ({why})");
        }
    }
}
