using System;
using System.IO;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using DR.AI;
using DR.Save;
using JDLC;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace DaveTheDiverCoop;

// Live observable regression test suite for Jungle DLC (above-water surface,
// evening sushi bar, underwater lake) and Boss fights (Great White Shark,
// Giant Squid legacy boss, Helicoprion).
//
// Designed so a human observer can watch every scenario execute clearly on
// screen with a top-center status banner, while automated assertions log
// PASS/FAIL verdicts to BepInEx/coop_boss_jungle_tests.log.
//
// Trigger:
//   - Set [Test] RunBossJungleSuite = true in dev.davethedivercoop.local.cfg, OR
//   - Press Left Shift + F5 in-game at any time.
internal static class CoopBossJungleTest
{
    private static ConfigEntry<bool> _autoRun;
    private static ConfigEntry<bool> _autoQuit;
    private static ConfigEntry<bool> _jungleHudOnly;

    private static bool _running;
    private static bool _autoStarted;
    private static bool _titleClicked;
    private static bool _shiftF5WasDown;
    private static int _stage;
    private static float _stageAt;
    private static float _sceneAt;
    private static string _lastScene = "";
    private static int _pass, _fail;

    private static string _bannerTitle = "";
    private static string _bannerDetail = "";
    private static GUIStyle _bannerStyle;

    // Per-scenario scratch state
    private static Vector3 _p1StartPos;
    private static Vector3 _p2StartPos;
    private static float _p2MaxDist;
    private static float _p2AccumMove;
    private static Vector3 _p2PrevPos;
    private static float _readySince;
    private static float _bossHpBefore;
    private static float _bossNextShotAt;
    private static bool _bossCutsceneSeen;
    private static bool _bossTargetP2Ok;
    private static bool _bossTargetP1Ok;
    private static bool _bossInvSyncOk;
    private static bool _p1AimTsChecked;
    private static float _p1AimTs;

    internal static bool Running => _running;

    internal static void Bind(ConfigFile config)
    {
        _autoRun = config.Bind("Test", "RunBossJungleSuite", false,
            "Auto-run the live observable Jungle DLC (surface + dive) & Boss Fight regression test suite on boot.");
        _autoQuit = config.Bind("Test", "BossJungleAutoQuit", true,
            "Quit the game 5 seconds after the live Boss & Jungle regression suite completes.");
        _jungleHudOnly = config.Bind("Test", "JungleHudDiagOnly", false,
            "Quick diagnostic: jump straight to DR_Jungle_Lake, dump HUD layout + screenshot, and quit.");
    }

    private static string LogPath => Path.Combine(Paths.BepInExRootPath, "coop_boss_jungle_tests.log");

    private static void Log(string line)
    {
        try { File.AppendAllText(LogPath, line + Environment.NewLine, Encoding.UTF8); }
        catch { }
    }

    private static void Result(bool ok, string name, string detail)
    {
        if (ok) _pass++; else _fail++;
        var v = ok ? "PASS" : "FAIL";
        Log($"{v,-9} {name}: {detail}");
        Plugin.Logger.LogInfo($"BossJungleTest: {v} {name}: {detail}");
    }

    private static SceneLoader Loader() =>
        (Singleton<GlobalSceneLoader>.hasInstance ? Singleton<GlobalSceneLoader>.Instance.sceneLoader : null)
        ?? Object.FindFirstObjectByType<SceneLoader>();

    private static void ClearFakeInputs()
    {
        P2Keys.Fake.Clear();
    }

    private static void Next(int stage, string title, string detail)
    {
        ClearFakeInputs();
        _stage = stage;
        _stageAt = Time.realtimeSinceStartup;
        _readySince = -1f;
        _bannerTitle = title;
        _bannerDetail = detail;
        Plugin.Logger.LogInfo($"BossJungleTest -> stage {stage}: {title} | {detail}");
    }

    private static void StartSuite()
    {
        _running = true;
        _pass = _fail = 0;
        try { File.WriteAllText(LogPath, $"==== Live Boss & Jungle Co-op Regression Suite  {DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}", Encoding.UTF8); }
        catch { }
        if (!P2Keys.Joined)
            P2Keys.JoinFromController();
        if (_jungleHudOnly != null && _jungleHudOnly.Value)
        {
            Next(30, "[DIAG] JUNGLE UNDERWATER LAKE HUD", "Jumping straight to DR_Jungle_Lake...");
            return;
        }
        Next(10, "[1/6] JUNGLE SURFACE (DR_Jungle_Lobby)", "Travelling to Jungle Village (Daytime)...");
    }

    internal static void Tick()
    {
        // Manual hotkey: Shift + F5
        var shift = P2Keys.IsDown(0xA0) || P2Keys.IsDown(0xA1);
        var f5 = P2Keys.IsDown(0x74);
        var combo = shift && f5;
        if (combo && !_shiftF5WasDown && !_running)
            StartSuite();
        _shiftF5WasDown = combo;

        var scene = SceneManager.GetActiveScene().name;
        if (scene != _lastScene)
        {
            _lastScene = scene;
            _sceneAt = Time.realtimeSinceStartup;
        }
        var sceneAge = Time.realtimeSinceStartup - _sceneAt;

        // Auto-boot from title screen when RunBossJungleSuite = true or JungleHudDiagOnly = true
        if (!_running)
        {
            var wantAuto = (_autoRun != null && _autoRun.Value) || (_jungleHudOnly != null && _jungleHudOnly.Value);
            if (!wantAuto || _autoStarted)
                return;

            if (scene == "DR_Title" && !_titleClicked && sceneAge > 4.5f)
            {
                var title = Object.FindFirstObjectByType<DR.Title.TitleManager>();
                if (title != null)
                {
                    _titleClicked = true;
                    _bannerTitle = "BOSS & JUNGLE LIVE SUITE";
                    _bannerDetail = "Loading save from title screen...";
                    Plugin.Logger.LogInfo("BossJungleTest: clicking ContinueGame on DR_Title");
                    title.ContinueGame();
                }
                return;
            }

            if (_titleClicked &&
                scene != "DR_Title" && scene != "DR_Logo" &&
                !scene.StartsWith("Empty", StringComparison.OrdinalIgnoreCase) &&
                sceneAge > 4f && Loader() != null && !Loader().IsChangingScene)
            {
                _autoStarted = true;
                StartSuite();
            }
            return;
        }

        if (!P2Keys.Joined)
            P2Keys.JoinFromController();

        var age = Time.realtimeSinceStartup - _stageAt;
        try
        {
            switch (_stage)
            {
                // =============================================================
                // SCENARIO 1: Jungle Surface Daytime (DR_Jungle_Lobby)
                // =============================================================
                case 10:
                {
                    var loader = Loader();
                    if (loader == null)
                    {
                        Result(false, "Scenario 1: Jungle Surface", "SceneLoader not found");
                        Next(20, "[2/6] JUNGLE NIGHT GRILL", "Travelling to DR_Jungle_SushiBar...");
                        break;
                    }
                    if (scene == "DR_Jungle_Lobby" && JungleCoop.InJungleSurface)
                    {
                        Next(11, "[1/6] JUNGLE SURFACE (DR_Jungle_Lobby)", "Waiting for P2 Spine clone & scene ready...");
                        break;
                    }
                    try
                    {
                        var dm = SingletonNoMono<DayManager>.Instance;
                        var save = SaveSystem.GetGameSave();
                        if (dm != null)
                        {
                            dm.CurrentTimeState = DayTimeState.Jungle_Day;
                            dm.SetLastCalendarDate(dm.TodayDateClamped);
                        }
                        if (save != null)
                        {
                            save.GameInfo.CurrentZone = ZoneType.Jungle;
                            save.JDLCContents.isProgressedFromNight = false;
                            save.JDLCContents.isProgressedFromEvening = false;
                            save.JDLCContents.currentTimePercent = 0;
                            save.JDLCContents.SetJungleEntryDestination(SceneType.jungle_lobby);
                        }
                        JDLCQualityController.EnsureJDLC();
                        loader.GoToJungleEntry(SceneTransitionType.None, SceneType.jungle_lobby, false, true, false, false);
                    }
                    catch (Exception e)
                    {
                        Result(false, "Scenario 1: Jungle Surface travel", $"exception: {e.Message}");
                        Next(20, "[2/6] JUNGLE NIGHT GRILL", "Travelling to DR_Jungle_SushiBar...");
                        break;
                    }
                    Next(11, "[1/6] JUNGLE SURFACE (DR_Jungle_Lobby)", "Loading Jungle Village & spawning P2...");
                    break;
                }

                case 11:
                    if (scene == "DR_Jungle_Lobby" && JungleCoop.InJungleSurface && JungleCoop.CanDrive)
                    {
                        if (_readySince < 0f) _readySince = Time.realtimeSinceStartup;
                        if (Time.realtimeSinceStartup - _readySince > 1.5f)
                        {
                            _p1StartPos = JungleCoop.Player1Village.transform.position;
                            _p2StartPos = JungleCoop.Player2Village.transform.position;
                            _p2PrevPos = _p2StartPos;
                            _p2AccumMove = 0f;
                            _p2MaxDist = 0f;
                            Next(12, "[1/6] JUNGLE SURFACE (DR_Jungle_Lobby)", "OBSERVE: P2 walking & sprinting independently on Jungle ground (8s)...");
                        }
                    }
                    else
                    {
                        _readySince = -1f;
                        if (age > 45f)
                        {
                            Result(false, "Scenario 1: Jungle Surface",
                                $"not ready within 45s (scene={scene}, inSurf={JungleCoop.InJungleSurface}, active={JungleCoop.Active}, canDrive={JungleCoop.CanDrive}, story={StoryCoop.InStory})");
                            Next(20, "[2/6] JUNGLE NIGHT GRILL", "Travelling to DR_Jungle_SushiBar...");
                        }
                    }
                    break;

                case 12:
                {
                    if (JungleCoop.Player2Village != null)
                    {
                        var cur = JungleCoop.Player2Village.transform.position;
                        _p2AccumMove += Vector3.Distance(cur, _p2PrevPos);
                        _p2PrevPos = cur;
                        _p2MaxDist = Mathf.Max(_p2MaxDist, Vector3.Distance(cur, _p2StartPos));
                    }

                    ClearFakeInputs();
                    if (age < 2.0f)
                    {
                        _bannerDetail = "OBSERVE: P2 walking RIGHT on Jungle surface...";
                        P2Keys.Fake.Add(P2Keys.Action.Right);
                    }
                    else if (age < 4.2f)
                    {
                        _bannerDetail = "OBSERVE: P2 SPRINTING DOWN-RIGHT on Jungle surface...";
                        P2Keys.Fake.Add(P2Keys.Action.Down);
                        P2Keys.Fake.Add(P2Keys.Action.Right);
                        P2Keys.Fake.Add(P2Keys.Action.Dash);
                    }
                    else if (age < 6.2f)
                    {
                        _bannerDetail = "OBSERVE: P2 walking LEFT on Jungle surface...";
                        P2Keys.Fake.Add(P2Keys.Action.Left);
                    }
                    else if (age < 8.0f)
                    {
                        _bannerDetail = "OBSERVE: P2 walking UP & returning near P1...";
                        P2Keys.Fake.Add(P2Keys.Action.Up);
                    }
                    else
                    {
                        ClearFakeInputs();
                        var p1 = JungleCoop.Player1Village;
                        var p2 = JungleCoop.Player2Village;
                        var p1Moved = p1 != null ? Vector3.Distance(p1.transform.position, _p1StartPos) : -1f;
                        var ctxIsP1 = JungleVillageSceneContextProvider.Current?.DaveController == p1;
                        var ok = p2 != null && _p2AccumMove > 1.0f && p1Moved < 0.6f && ctxIsP1;
                        Result(ok, "Scenario 1: Jungle Surface (DR_Jungle_Lobby)",
                            $"p2AccumMove={_p2AccumMove:F2}m maxDisp={_p2MaxDist:F2}m p1Moved={p1Moved:F2}m ctxIsP1={ctxIsP1}");
                        Next(20, "[2/6] JUNGLE NIGHT GRILL (DR_Jungle_SushiBar)", "Travelling to Jungle Evening Grill/Sushi Bar...");
                    }
                    break;
                }

                // =============================================================
                // SCENARIO 2: Jungle Evening Grill / Sushi Bar (DR_Jungle_SushiBar)
                // =============================================================
                case 20:
                {
                    var loader = Loader();
                    if (loader == null)
                    {
                        Result(false, "Scenario 2: Jungle Night Grill", "SceneLoader not found");
                        Next(30, "[3/6] JUNGLE UNDERWATER LAKE", "Travelling to DR_Jungle_Lake...");
                        break;
                    }
                    try
                    {
                        var dm = SingletonNoMono<DayManager>.Instance;
                        var save = SaveSystem.GetGameSave();
                        if (dm != null) dm.CurrentTimeState = DayTimeState.Jungle_Evening;
                        if (save != null) save.GameInfo.CurrentZone = ZoneType.Jungle;
                        JDLCQualityController.EnsureJDLC();
                        loader.GoToJungleSushibar(SceneTransitionType.None, false, true, false, false);
                    }
                    catch (Exception e)
                    {
                        Result(false, "Scenario 2: Jungle Night Grill travel", $"exception: {e.Message}");
                        Next(30, "[3/6] JUNGLE UNDERWATER LAKE", "Travelling to DR_Jungle_Lake...");
                        break;
                    }
                    Next(21, "[2/6] JUNGLE NIGHT GRILL (DR_Jungle_SushiBar)", "Loading Jungle Sushi Bar & spawning P2...");
                    break;
                }

                case 21:
                    if (scene == "DR_Jungle_SushiBar" && JungleCoop.InJungleSushi && JungleCoop.CanDrive)
                    {
                        if (_readySince < 0f) _readySince = Time.realtimeSinceStartup;
                        if (Time.realtimeSinceStartup - _readySince > 1.8f)
                        {
                            _p1StartPos = JungleCoop.Player1Sushi.transform.position;
                            _p2StartPos = JungleCoop.Player2Sushi.transform.position;
                            _p2PrevPos = _p2StartPos;
                            _p2AccumMove = 0f;
                            _p2MaxDist = 0f;
                            Next(22, "[2/6] JUNGLE NIGHT GRILL (DR_Jungle_SushiBar)", "OBSERVE: P2 walking & dashing in Jungle Grill (6s)...");
                        }
                    }
                    else
                    {
                        _readySince = -1f;
                        if (age > 45f)
                        {
                            Result(false, "Scenario 2: Jungle Night Grill",
                                $"not ready within 45s (scene={scene}, inSushi={JungleCoop.InJungleSushi}, active={JungleCoop.Active}, canDrive={JungleCoop.CanDrive})");
                            Next(30, "[3/6] JUNGLE UNDERWATER LAKE", "Travelling to DR_Jungle_Lake...");
                        }
                    }
                    break;

                case 22:
                {
                    if (JungleCoop.Player2Sushi != null)
                    {
                        var cur = JungleCoop.Player2Sushi.transform.position;
                        _p2AccumMove += Vector3.Distance(cur, _p2PrevPos);
                        _p2PrevPos = cur;
                        _p2MaxDist = Mathf.Max(_p2MaxDist, Vector3.Distance(cur, _p2StartPos));
                    }

                    ClearFakeInputs();
                    if (age < 2.0f)
                    {
                        _bannerDetail = "OBSERVE: P2 moving RIGHT across Jungle Grill...";
                        P2Keys.Fake.Add(P2Keys.Action.Right);
                    }
                    else if (age < 4.0f)
                    {
                        _bannerDetail = "OBSERVE: P2 DASHING LEFT across Jungle Grill...";
                        P2Keys.Fake.Add(P2Keys.Action.Left);
                        P2Keys.Fake.Add(P2Keys.Action.Dash);
                    }
                    else if (age < 5.5f)
                    {
                        _bannerDetail = "OBSERVE: P2 moving DOWN...";
                        P2Keys.Fake.Add(P2Keys.Action.Down);
                    }
                    else
                    {
                        ClearFakeInputs();
                        var p1 = JungleCoop.Player1Sushi;
                        var p2 = JungleCoop.Player2Sushi;
                        var p1Moved = p1 != null ? Vector3.Distance(p1.transform.position, _p1StartPos) : -1f;
                        var mgrIsP1 = JungleSushiBarSceneManager.instance?.Dave == p1;
                        var ok = p2 != null && _p2AccumMove > 0.6f && p1Moved < 0.6f && mgrIsP1;
                        Result(ok, "Scenario 2: Jungle Night Grill (DR_Jungle_SushiBar)",
                            $"p2AccumMove={_p2AccumMove:F2}m maxDisp={_p2MaxDist:F2}m p1Moved={p1Moved:F2}m mgrIsP1={mgrIsP1}");
                        Next(30, "[3/6] JUNGLE UNDERWATER LAKE (DR_Jungle_Lake)", "Diving into Jungle Lake...");
                    }
                    break;
                }

                // =============================================================
                // SCENARIO 3: Jungle Underwater Dive (DR_Jungle_Lake)
                // =============================================================
                case 30:
                {
                    var loader = Loader();
                    if (loader == null)
                    {
                        Result(false, "Scenario 3: Jungle Lake Dive", "SceneLoader not found");
                        Next(40, "[4/6] BOSS #1: GREAT WHITE SHARK", "Travelling to Boss_008_Great_White_Shark...");
                        break;
                    }
                    if (loader.IsChangingScene && age < 15f)
                        break;
                    try
                    {
                        var dm = SingletonNoMono<DayManager>.Instance;
                        var save = SaveSystem.GetGameSave();
                        if (dm != null) dm.CurrentTimeState = DayTimeState.Jungle_Day;
                        if (save != null) save.GameInfo.CurrentZone = ZoneType.Jungle;
                        JDLCQualityController.EnsureJDLC();
                        loader.GoToInGameEntry("DR_Jungle_Lake", SceneTransitionType.None, false);
                    }
                    catch (Exception e)
                    {
                        Result(false, "Scenario 3: Jungle Lake travel", $"exception: {e.Message}");
                        Next(40, "[4/6] BOSS #1: GREAT WHITE SHARK", "Travelling to Boss_008_Great_White_Shark...");
                        break;
                    }
                    Next(31, "[3/6] JUNGLE UNDERWATER LAKE (DR_Jungle_Lake)", "Loading Jungle Lake & spawning P2 diver...");
                    break;
                }

                case 31:
                    if (scene == "DR_Jungle_Lake" && SecondDiver.Player1 != null && SecondDiver.Player2 != null && age > 3f)
                    {
                        _p1StartPos = SecondDiver.Player1.transform.position;
                        _p2StartPos = SecondDiver.Player2.transform.position;
                        _p2PrevPos = _p2StartPos;
                        _p2AccumMove = 0f;
                        _p1AimTsChecked = false;
                        _p1AimTs = 1f;
                        Next(32, "[3/6] JUNGLE UNDERWATER LAKE (DR_Jungle_Lake)", "OBSERVE: Split-screen swim, harpoon aim/fire & P1 bullet-time check (9s)...");
                    }
                    else if (age > 45f)
                    {
                        Result(false, "Scenario 3: Jungle Lake Dive",
                            $"not ready within 45s (scene={scene}, p1={SecondDiver.Player1 != null}, p2={SecondDiver.Player2 != null})");
                        Next(40, "[4/6] BOSS #1: GREAT WHITE SHARK", "Travelling to Boss_008_Great_White_Shark...");
                    }
                    break;

                case 32:
                {
                    var p1 = SecondDiver.Player1;
                    var p2 = SecondDiver.Player2;
                    if (p2 != null)
                    {
                        var cur = p2.transform.position;
                        _p2AccumMove += Vector3.Distance(cur, _p2PrevPos);
                        _p2PrevPos = cur;
                    }

                    ClearFakeInputs();
                    if (age < 3.0f)
                    {
                        _bannerDetail = "OBSERVE: P2 swimming RIGHT & DOWN in Jungle Lake (split-screen)...";
                        P2Keys.Fake.Add(P2Keys.Action.Right);
                        P2Keys.Fake.Add(P2Keys.Action.Down);
                    }
                    else if (age < 5.5f)
                    {
                        _bannerDetail = "OBSERVE: P2 swimming LEFT & aiming harpoon...";
                        P2Keys.Fake.Add(P2Keys.Action.Left);
                    }
                    else if (age < 7.5f)
                    {
                        _bannerDetail = "OBSERVE: P2 aiming & firing harpoon + P1 bullet-time isolation check...";
                        if (p2 != null)
                        {
                            p2.aimInput = Vector2.right;
                            p2.aimInputRight = Vector2.right;
                        }
                        P2Keys.Fake.Add(P2Keys.Action.Ok);
                        if (age > 6.5f)
                            P2Keys.Fake.Add(P2Keys.Action.Fire);
                        if (!_p1AimTsChecked && p1 != null)
                        {
                            _p1AimTsChecked = true;
                            try
                            {
                                SingletonNoMono<TimeManager>.Instance.SetTimeScale(TimeScaleController.Type.FocusLayer, 0.25f, null);
                                _p1AimTs = Time.timeScale;
                                SingletonNoMono<TimeManager>.Instance.SetTimeScale(TimeScaleController.Type.FocusLayer, 1f, null);
                            }
                            catch { }
                        }
                    }
                    else
                    {
                        ClearFakeInputs();
                        var noDupMetaGun = p2 != null && p2.GetComponent<InGameMetaGunSystem>() == null;
                        var splitOn = SplitScreenCamera.Active;
                        var invOk = p2 != null && p2.InvicibleDuration > 0.5f;
                        var tsOk = Mathf.Abs(_p1AimTs - 1f) < 0.02f;
                        var o2RectOk = CheckRectOnRight(P2Oxygen.Panel?.transform.Find("O2_GaugeBg") as RectTransform, out var o2MinX, out var o2MaxX);
                        var eqRectOk = CheckRectOnRight(P2Hud.Copy?.GetComponent<RectTransform>(), out var eqMinX, out var eqMaxX) && eqMinX >= 0.53f && eqMaxX <= 0.80f;

                        // Bug #1 regression check: P2 far from P1 using harpoon/weapon/zoom must NEVER pull or zoom P1's camera.
                        var camIsolated = VerifyP1CameraIsolatedFromP2(p1, p2, out var camDetail);

                        var ok = p2 != null && _p2AccumMove > 1.2f && noDupMetaGun && splitOn && invOk && tsOk && o2RectOk && eqRectOk && camIsolated;
                        Result(ok, "Scenario 3: Jungle Underwater Lake (DR_Jungle_Lake)",
                            $"p2Swam={_p2AccumMove:F2}m split={splitOn} noDupMetaGun={noDupMetaGun} invDur={p2?.InvicibleDuration:F2}s p1BulletTimeTS={_p1AimTs:F2} p2O2X=[{o2MinX:F2}..{o2MaxX:F2}] p2EqX=[{eqMinX:F2}..{eqMaxX:F2}] {camDetail}");
                        try
                        {
                            HudDump.Dump("Scenario 3 DR_Jungle_Lake");
                            ScreenCapture.CaptureScreenshot(Path.Combine(Paths.BepInExRootPath, "hud_DR_Jungle_Lake.png"));
                        }
                        catch { }
                        Next(38, "[3->4] RETURNING TO BLUEHOLE BOAT", "Resetting Jungle zone cleanly via DR_Lobby & verifying Boat P2...");
                    }
                    break;
                }

                // Clean transition from Jungle Lake -> Bluehole Boat (initializes VillageManager async)
                case 38:
                {
                    try
                    {
                        // Clear dive-result flags so returning from automated Jungle Lake doesn't block
                        // DR_Lobby on the DiveResult summary popup waiting for a mouse click.
                        if (SingletonNoMono<SceneContext>.hasInstance && SingletonNoMono<SceneContext>.Instance != null)
                        {
                            SingletonNoMono<SceneContext>.Instance.SceneType = SceneType.none;
                            SingletonNoMono<SceneContext>.Instance.PreviousSceneType = SceneType.none;
                        }
                        var gs = SaveSystem.GetGameSave();
                        if (gs != null) gs.GameInfo.ShouldShowDiveResult = false;
                        TravelHelper.FromJungleToBluehole(isSkipSceneMove: false);
                        // Avoid random Dredge fog morning dialogue interrupting the automated boat walk check.
                        if (SingletonNoMono<WeatherManager>.hasInstance && SingletonNoMono<WeatherManager>.Instance != null)
                            SingletonNoMono<WeatherManager>.Instance.ChangeCurrentWeather(WeatherType.Sunny);
                        if (gs != null && SingletonNoMono<DayManager>.hasInstance && SingletonNoMono<DayManager>.Instance != null)
                        {
                            gs.GameInfo.LastShowDredgeLobbyDialogueDateTicks = SingletonNoMono<DayManager>.Instance.TodayDate.Ticks;
                            gs.GameInfo.LastShowDredgeLobbyDialogueDaytime = (int)SingletonNoMono<DayManager>.Instance.CurrentTimeState;
                        }
                    }
                    catch (Exception e)
                    {
                        Plugin.Logger.LogWarning($"BossJungleTest FromJungleToBluehole fallback: {e.Message}");
                        var dm = SingletonNoMono<DayManager>.Instance;
                        if (dm != null) dm.CurrentTimeState = DayTimeState.Morning;
                        var save = SaveSystem.GetGameSave();
                        if (save != null) save.GameInfo.CurrentZone = ZoneType.Bluehole;
                        JDLCQualityController.RestoreDefault();
                        Loader()?.GoToLobbyEntry();
                    }
                    Next(39, "[3->4] RETURNING TO BLUEHOLE BOAT", "Waiting for DR_Lobby ready before launching Boss #1...");
                    break;
                }

                case 39:
                {
                    var loader = Loader();
                    // Dismiss any random morning NPC dialogue (e.g. Udo weekend greeting) before measuring boat movement.
                    if (StoryCoop.InStory)
                    {
                        if (Singleton<DialogueManager>.hasInstance && Singleton<DialogueManager>.Instance != null &&
                            Singleton<DialogueManager>.Instance.IsPlaying)
                        {
                            try { Singleton<DialogueManager>.Instance.OnSkip(); } catch { }
                        }
                        if (age < 25f)
                            break;
                    }
                    var lobbySettled = scene == "DR_Lobby" &&
                        sceneAge > 5.0f &&
                        (loader == null || !loader.IsChangingScene) &&
                        Singleton<LobbyManager>.hasInstance &&
                        BoatDiver.FreeMode && BoatDiver.CanDriveBoat;
                    if (lobbySettled)
                    {
                        _p1StartPos = BoatDiver.Player1Transform.position;
                        _p2StartPos = BoatDiver.Player2Transform.position;
                        _p2PrevPos = _p2StartPos;
                        _p2AccumMove = 0f;
                        _p2MaxDist = 0f;
                        Next(395, "[BOAT] BLUEHOLE BOAT (DR_Lobby)", "OBSERVE: P2 walking/dashing freely on boat & clamped inside deck bounds (5s)...");
                    }
                    else if (age > 45f)
                    {
                        Plugin.Logger.LogWarning($"BossJungleTest: DR_Lobby wait timed out (scene={scene}, sceneAge={sceneAge:F1}s, changing={loader?.IsChangingScene}, boatFree={BoatDiver.FreeMode}, boatDrive={BoatDiver.CanDriveBoat}, reason={BoatDiver.DriveBlockReason})");
                        if (_jungleHudOnly != null && _jungleHudOnly.Value)
                        {
                            Result(false, "Scenario Boat: Bluehole Boat P2", $"not ready (scene={scene}, free={BoatDiver.FreeMode}, drive={BoatDiver.CanDriveBoat}, reason={BoatDiver.DriveBlockReason})");
                            Next(70, "DIAGNOSTIC COMPLETE", "Boat test timed out");
                            break;
                        }
                        Next(40, "[4/6] BOSS #1: GREAT WHITE SHARK", "Loading Boss_008_Great_White_Shark...");
                    }
                    break;
                }

                case 395:
                {
                    if (StoryCoop.InStory)
                    {
                        ClearFakeInputs();
                        if (Singleton<DialogueManager>.hasInstance && Singleton<DialogueManager>.Instance != null &&
                            Singleton<DialogueManager>.Instance.IsPlaying)
                        {
                            try { Singleton<DialogueManager>.Instance.OnSkip(); } catch { }
                        }
                        _stageAt += Time.unscaledDeltaTime;
                        break;
                    }
                    var p2Tr = BoatDiver.Player2Transform;
                    var p1Tr = BoatDiver.Player1Transform;
                    if (p2Tr != null)
                    {
                        var cur = p2Tr.position;
                        _p2AccumMove += Vector3.Distance(cur, _p2PrevPos);
                        _p2PrevPos = cur;
                        _p2MaxDist = Mathf.Max(_p2MaxDist, Mathf.Abs(cur.x - _p2StartPos.x));
                    }

                    ClearFakeInputs();
                    if (age < 2.2f)
                    {
                        _bannerDetail = "OBSERVE: Boat P2 walking LEFT to deck edge (clamped inside boat)...";
                        P2Keys.Fake.Add(P2Keys.Action.Left);
                        P2Keys.Fake.Add(P2Keys.Action.Dash);
                    }
                    else if (age < 4.4f)
                    {
                        _bannerDetail = "OBSERVE: Boat P2 dashing RIGHT across boat deck...";
                        P2Keys.Fake.Add(P2Keys.Action.Right);
                        P2Keys.Fake.Add(P2Keys.Action.Dash);
                        if (age > 3.2f && age < 3.4f)
                        {
                            try { ScreenCapture.CaptureScreenshot(Path.Combine(Paths.BepInExRootPath, "hud_DR_Lobby.png")); } catch { }
                        }
                    }
                    else
                    {
                        ClearFakeInputs();
                        var p2X = p2Tr != null ? p2Tr.position.x : 999f;
                        var p1Moved = p1Tr != null ? Vector3.Distance(p1Tr.position, _p1StartPos) : -1f;
                        // Verify P1 moving to the extreme left deck edge never pushes P2 outside deck bounds.
                        var p2StayedInBoundsOnP1Edge = true;
                        if (p1Tr != null && p2Tr != null && BoatDiver.HasDeckBounds)
                        {
                            var savedP1 = p1Tr.position;
                            p1Tr.position = new Vector3(BoatDiver.DeckMinX, savedP1.y, savedP1.z);
                            BoatDiver.Tick();
                            var xAfterEdge = p2Tr.position.x;
                            p2StayedInBoundsOnP1Edge = xAfterEdge >= BoatDiver.DeckMinX - 0.05f && xAfterEdge <= BoatDiver.DeckMaxX + 0.05f;
                            p1Tr.position = savedP1;
                        }
                        var inBounds = BoatDiver.HasDeckBounds && p2X >= BoatDiver.DeckMinX - 0.05f && p2X <= BoatDiver.DeckMaxX + 0.05f && p2StayedInBoundsOnP1Edge;
                        var ok = BoatDiver.FreeMode && _p2AccumMove > 1.0f && p1Moved < 0.25f && inBounds;
                        Result(ok, "Scenario Boat: Bluehole Boat P2 (DR_Lobby)",
                            $"free={BoatDiver.FreeMode} p2Moved={_p2AccumMove:F2}m maxDisp={_p2MaxDist:F2}m p1Moved={p1Moved:F2}m inBounds={inBounds} (x={p2X:F2} in [{BoatDiver.DeckMinX:F2}..{BoatDiver.DeckMaxX:F2}], p1EdgeSafe={p2StayedInBoundsOnP1Edge})");
                        if (_jungleHudOnly != null && _jungleHudOnly.Value)
                        {
                            Next(70, "DIAGNOSTIC COMPLETE", $"Verdict: {_pass} PASS, {_fail} FAIL");
                            break;
                        }
                        Next(40, "[4/6] BOSS #1: GREAT WHITE SHARK", "Loading Boss_008_Great_White_Shark...");
                    }
                    break;
                }

                // =============================================================
                // SCENARIO 4: Boss #1 — Great White Shark (SA Boss)
                // =============================================================
                case 40:
                {
                    var loader = Loader();
                    if (loader == null)
                    {
                        Result(false, "Scenario 4: Boss Great White Shark", "SceneLoader not found");
                        Next(50, "[5/6] BOSS #2: MANTIS SHRIMP", "Loading Mantis Shrimp Boss...");
                        break;
                    }
                    if (loader.IsChangingScene && age < 15f)
                        break;
                    try
                    {
                        var dm = SingletonNoMono<DayManager>.Instance;
                        if (dm != null) dm.CurrentTimeState = DayTimeState.Morning;
                        loader.GoToBossScene(EnumBossFishType.k_Boss_GreatWhiteShark);
                    }
                    catch (Exception e)
                    {
                        Result(false, "Scenario 4: Great White Shark travel", $"exception: {e.Message}");
                        Next(50, "[5/6] BOSS #2: MANTIS SHRIMP", "Loading Mantis Shrimp Boss...");
                        break;
                    }
                    Next(41, "[4/6] BOSS #1: GREAT WHITE SHARK", "Loading Boss_008_Great_White_Shark & watching intro cutscene...");
                    break;
                }

                case 41:
                    if (scene.IndexOf("Great_White", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        SecondDiver.Player1 != null && SecondDiver.Player2 != null)
                    {
                        if (BossCoop.InBossCutscene)
                        {
                            _bossCutsceneSeen = true;
                            _bannerDetail = "OBSERVE: Boss intro cutscene active — camera yielded & P2 protected...";
                        }
                        if ((!BossCoop.InBossCutscene && age > 3.5f) || age > 18f)
                        {
                            var bossAi = FindActiveBossAI();
                            _bossHpBefore = bossAi != null ? bossAi.HP : -1f;
                            _p2PrevPos = SecondDiver.Player2.transform.position;
                            _p2AccumMove = 0f;
                            _bossNextShotAt = 0f;
                            _bossTargetP2Ok = false;
                            _bossTargetP1Ok = false;
                            _bossInvSyncOk = true;
                            Next(42, "[4/6] BOSS #1: GREAT WHITE SHARK", "OBSERVE: Live 2P combat — retargeting, P2 dodging & firing at shark (10s)...");
                        }
                    }
                    else if (age > 45f)
                    {
                        Result(false, "Scenario 4: Boss Great White Shark", $"scene/P2 not ready within 45s (scene={scene})");
                        Next(50, "[5/6] BOSS #2: GIANT SQUID (Legacy)", "Loading Giant Squid Boss...");
                    }
                    break;

                case 42:
                {
                    var p1 = SecondDiver.Player1;
                    var p2 = SecondDiver.Player2;
                    var bossAi = FindActiveBossAI();
                    if (p1 != null && p2 != null)
                    {
                        KeepDiversAlive(p1, p2);
                        var cur = p2.transform.position;
                        _p2AccumMove += Vector3.Distance(cur, _p2PrevPos);
                        _p2PrevPos = cur;
                        if (p1.ContainInvincibleReason(InvincibleCallerType.Boss) != p2.ContainInvincibleReason(InvincibleCallerType.Boss))
                            _bossInvSyncOk = false;
                    }

                    ClearFakeInputs();
                    if (age < 2.0f && bossAi != null && p1 != null && p2 != null)
                    {
                        _bannerDetail = "OBSERVE: Placing P2 closer to Great White Shark — verifying aggro retargets P2...";
                        BossCoop.RetargetNow();
                        var nearest = BossCoop.NearestAliveDiver(bossAi.transform.position);
                        if (nearest == p2 && bossAi.Target == p2.transform)
                            _bossTargetP2Ok = true;
                        else if (age < 0.6f)
                        {
                            // Swim P2 toward boss side
                            var dir = bossAi.transform.position - p2.transform.position;
                            DriveDir(dir);
                        }
                    }
                    else if (age < 8.5f && bossAi != null && p2 != null)
                    {
                        _bannerDetail = $"OBSERVE: P2 aiming & firing at Great White Shark (HP={bossAi.HP:F0})...";
                        BossCoop.RetargetNow();
                        var nearest = BossCoop.NearestAliveDiver(bossAi.transform.position);
                        if (nearest == p2 && bossAi.Target == p2.transform)
                            _bossTargetP2Ok = true;
                        if (nearest == p1 && bossAi.Target == p1.transform)
                            _bossTargetP1Ok = true;

                        var toBoss = (Vector2)(bossAi.transform.position - p2.transform.position);
                        if (toBoss.sqrMagnitude > 0.01f)
                        {
                            var aim = toBoss.normalized;
                            p2.aimInput = aim;
                            p2.aimInputRight = aim;
                        }
                        if (age > 2.2f && age < 4.0f)
                        {
                            DriveDir(toBoss.magnitude > 6f ? toBoss : new Vector2(-toBoss.y, toBoss.x));
                        }
                        else
                        {
                            P2Keys.Fake.Add(P2Keys.Action.Ok);
                            if (Time.realtimeSinceStartup >= _bossNextShotAt)
                            {
                                P2Keys.Fake.Add(P2Keys.Action.Fire);
                                _bossNextShotAt = Time.realtimeSinceStartup + 1.1f;
                            }
                        }
                    }
                    else
                    {
                        ClearFakeInputs();
                        var hpAfter = bossAi != null ? bossAi.HP : -1f;
                        // Explicit retarget verification if both divers happened to stay on one side
                        if (!_bossTargetP2Ok && bossAi != null && p1 != null && p2 != null)
                        {
                            var savedP2 = p2.transform.position;
                            p2.transform.position = bossAi.transform.position + new Vector3(-2.5f, 0f, 0f);
                            BossCoop.RetargetNow();
                            _bossTargetP2Ok = bossAi.Target == p2.transform;
                            p2.transform.position = savedP2;
                        }
                        var hurtStuck = p2 != null && p2.characterAnimator != null &&
                            p2.characterAnimator.GetCurrentAnimatorStateInfo(0).IsName("Hit") && !p2.IsHurtFreeze;
                        var ok = BossCoop.InBossFight && _bossInvSyncOk && _bossTargetP2Ok && !hurtStuck;
                        Result(ok, "Scenario 4: Boss #1 Great White Shark (SA Boss)",
                            $"inBoss={BossCoop.InBossFight} cutsceneSeen={_bossCutsceneSeen} invSync={_bossInvSyncOk} targetP2={_bossTargetP2Ok} targetP1={_bossTargetP1Ok} bossHP={_bossHpBefore:F0}->{hpAfter:F0} p2Moved={_p2AccumMove:F2}m hurtStuck={hurtStuck}");
                        Next(50, "[5/6] BOSS #2: MANTIS SHRIMP (Boss_006)", "Loading Mantis Shrimp Boss...");
                    }
                    break;
                }

                // =============================================================
                // SCENARIO 5: Boss #2 — Mantis Shrimp (Boss_006_MantisShrimp)
                // =============================================================
                case 50:
                {
                    var loader = Loader();
                    if (loader == null)
                    {
                        Result(false, "Scenario 5: Boss Mantis Shrimp", "SceneLoader not found");
                        Next(60, "[6/6] BOSS #3: HELICOPRION", "Loading Helicoprion Boss...");
                        break;
                    }
                    if (loader.IsChangingScene && age < 15f)
                        break;
                    try { loader.GoToBossScene(EnumBossFishType.k06_Boss_MantisShrimp); }
                    catch (Exception e)
                    {
                        Result(false, "Scenario 5: Mantis Shrimp travel", $"exception: {e.Message}");
                        Next(60, "[6/6] BOSS #3: HELICOPRION", "Loading Helicoprion Boss...");
                        break;
                    }
                    Next(51, "[5/6] BOSS #2: MANTIS SHRIMP (Boss_006)", "Loading Boss_006_MantisShrimp & spawning P2...");
                    break;
                }

                case 51:
                    if (scene.IndexOf("MantisShrimp", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        SecondDiver.Player1 != null && SecondDiver.Player2 != null)
                    {
                        if (BossCoop.InBossCutscene)
                        {
                            _bossCutsceneSeen = true;
                            _bannerDetail = "OBSERVE: Mantis Shrimp intro cutscene — camera yielded & P2 protected...";
                        }
                        if ((!BossCoop.InBossCutscene && sceneAge > 3.5f) || age > 18f)
                        {
                            var bossAi = FindActiveBossAI();
                            _bossHpBefore = bossAi != null ? bossAi.HP : -1f;
                            _p2PrevPos = SecondDiver.Player2.transform.position;
                            _p2AccumMove = 0f;
                            _bossNextShotAt = 0f;
                            _bossTargetP2Ok = false;
                            _bossInvSyncOk = true;
                            Next(52, "[5/6] BOSS #2: MANTIS SHRIMP (Boss_006)", "OBSERVE: Live Mantis Shrimp combat — cachedPlayer retargeting, dodging & firing (10s)...");
                        }
                    }
                    else if (age > 45f)
                    {
                        Result(false, "Scenario 5: Boss Mantis Shrimp", $"not ready within 45s (scene={scene})");
                        Next(60, "[6/6] BOSS #3: HELICOPRION", "Loading Helicoprion Boss...");
                    }
                    break;

                case 52:
                {
                    var p1 = SecondDiver.Player1;
                    var p2 = SecondDiver.Player2;
                    var bossAi = FindActiveBossAI();
                    var mantis = Object.FindFirstObjectByType<BossMantisShrimpController>();
                    if (p1 != null && p2 != null)
                    {
                        KeepDiversAlive(p1, p2);
                        var cur = p2.transform.position;
                        _p2AccumMove += Vector3.Distance(cur, _p2PrevPos);
                        _p2PrevPos = cur;
                        if (p1.ContainInvincibleReason(InvincibleCallerType.Boss) != p2.ContainInvincibleReason(InvincibleCallerType.Boss))
                            _bossInvSyncOk = false;
                    }

                    ClearFakeInputs();
                    if (age < 9.0f && p2 != null)
                    {
                        BossCoop.RetargetNow();
                        var targetPos = bossAi != null ? bossAi.transform.position
                            : mantis != null ? mantis.transform.position
                            : p2.transform.position + Vector3.right * 6f;
                        if (bossAi != null && BossCoop.NearestAliveDiver(targetPos) == p2 && bossAi.Target == p2.transform)
                            _bossTargetP2Ok = true;
                        if (mantis != null && mantis.cachedPlayer == p2)
                            _bossTargetP2Ok = true;

                        var toBoss = (Vector2)(targetPos - p2.transform.position);
                        _bannerDetail = $"OBSERVE: P2 fighting Mantis Shrimp (HP={bossAi?.HP ?? -1f:F0}, targetP2={_bossTargetP2Ok})...";
                        if (age < 3.0f)
                        {
                            DriveDir(toBoss.magnitude > 5f ? toBoss : Vector2.up);
                        }
                        else
                        {
                            var aim = toBoss.sqrMagnitude > 0.01f ? toBoss.normalized : Vector2.right;
                            p2.aimInput = aim;
                            p2.aimInputRight = aim;
                            P2Keys.Fake.Add(P2Keys.Action.Ok);
                            if (Time.realtimeSinceStartup >= _bossNextShotAt)
                            {
                                P2Keys.Fake.Add(P2Keys.Action.Fire);
                                _bossNextShotAt = Time.realtimeSinceStartup + 1.1f;
                            }
                        }
                    }
                    else
                    {
                        ClearFakeInputs();
                        var hpAfter = bossAi != null ? bossAi.HP : -1f;
                        if (!_bossTargetP2Ok && p1 != null && p2 != null && (bossAi != null || mantis != null))
                        {
                            var refPos = bossAi != null ? bossAi.transform.position : mantis.transform.position;
                            var saved = p2.transform.position;
                            p2.transform.position = refPos + new Vector3(-2.5f, 0f, 0f);
                            BossCoop.RetargetNow();
                            _bossTargetP2Ok = (bossAi != null && bossAi.Target == p2.transform) ||
                                              (mantis != null && mantis.cachedPlayer == p2);
                            p2.transform.position = saved;
                        }
                        var hurtStuck = p2 != null && p2.characterAnimator != null &&
                            p2.characterAnimator.GetCurrentAnimatorStateInfo(0).IsName("Hit") && !p2.IsHurtFreeze;
                        var ok = BossCoop.InBossFight && _bossInvSyncOk && _bossTargetP2Ok && _p2AccumMove > 1.0f && !hurtStuck;
                        Result(ok, "Scenario 5: Boss #2 Mantis Shrimp (Boss_006)",
                            $"inBoss={BossCoop.InBossFight} mantisFound={mantis != null} invSync={_bossInvSyncOk} targetP2={_bossTargetP2Ok} bossHP={_bossHpBefore:F0}->{hpAfter:F0} p2Moved={_p2AccumMove:F2}m hurtStuck={hurtStuck}");
                        Next(60, "[6/6] BOSS #3: HELICOPRION (Boss_009)", "Loading Helicoprion Boss...");
                    }
                    break;
                }

                // =============================================================
                // SCENARIO 6: Boss #3 — Helicoprion (SA Charging Boss + AddSecondTarget)
                // =============================================================
                case 60:
                {
                    var loader = Loader();
                    if (loader == null)
                    {
                        Result(false, "Scenario 6: Boss Helicoprion", "SceneLoader not found");
                        Next(70, "BOSS & JUNGLE SUITE COMPLETE", "");
                        break;
                    }
                    if (loader.IsChangingScene && age < 15f)
                        break;
                    try { loader.GoToBossScene(EnumBossFishType.k_Boss_Helicoprion); }
                    catch (Exception e)
                    {
                        Result(false, "Scenario 6: Helicoprion travel", $"exception: {e.Message}");
                        Next(70, "BOSS & JUNGLE SUITE COMPLETE", "");
                        break;
                    }
                    Next(61, "[6/6] BOSS #3: HELICOPRION (Boss_009)", "Loading Boss_009_Helicoprion & waiting for intro...");
                    break;
                }

                case 61:
                    if (scene.IndexOf("Helicoprion", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        SecondDiver.Player1 != null && SecondDiver.Player2 != null)
                    {
                        if (BossCoop.InBossCutscene)
                            _bannerDetail = "OBSERVE: Helicoprion intro cutscene — camera yielded...";
                        if ((!BossCoop.InBossCutscene && age > 3.5f) || age > 18f)
                        {
                            var bossAi = FindActiveBossAI();
                            _bossHpBefore = bossAi != null ? bossAi.HP : -1f;
                            _p2PrevPos = SecondDiver.Player2.transform.position;
                            _p2AccumMove = 0f;
                            _bossNextShotAt = 0f;
                            _bossTargetP2Ok = false;
                            _bossInvSyncOk = true;
                            Next(62, "[6/6] BOSS #3: HELICOPRION (Boss_009)", "OBSERVE: Live Helicoprion combat — retargeting, dodging & firing (10s)...");
                        }
                    }
                    else if (age > 45f)
                    {
                        Result(false, "Scenario 6: Boss Helicoprion", $"not ready within 45s (scene={scene})");
                        Next(70, "BOSS & JUNGLE SUITE COMPLETE", "");
                    }
                    break;

                case 62:
                {
                    var p1 = SecondDiver.Player1;
                    var p2 = SecondDiver.Player2;
                    var bossAi = FindActiveBossAI();
                    if (p1 != null && p2 != null)
                    {
                        KeepDiversAlive(p1, p2);
                        var cur = p2.transform.position;
                        _p2AccumMove += Vector3.Distance(cur, _p2PrevPos);
                        _p2PrevPos = cur;
                        if (p1.ContainInvincibleReason(InvincibleCallerType.Boss) != p2.ContainInvincibleReason(InvincibleCallerType.Boss))
                            _bossInvSyncOk = false;
                    }

                    ClearFakeInputs();
                    if (age < 9.0f && bossAi != null && p2 != null)
                    {
                        BossCoop.RetargetNow();
                        if (BossCoop.NearestAliveDiver(bossAi.transform.position) == p2 && bossAi.Target == p2.transform)
                            _bossTargetP2Ok = true;

                        var toBoss = (Vector2)(bossAi.transform.position - p2.transform.position);
                        _bannerDetail = $"OBSERVE: P2 fighting Helicoprion (HP={bossAi.HP:F0}, target={(bossAi.Target == p2.transform ? "P2" : "P1")})...";
                        if (age < 3.0f)
                        {
                            DriveDir(toBoss.magnitude > 5f ? toBoss : Vector2.up);
                        }
                        else
                        {
                            var aim = toBoss.sqrMagnitude > 0.01f ? toBoss.normalized : Vector2.right;
                            p2.aimInput = aim;
                            p2.aimInputRight = aim;
                            P2Keys.Fake.Add(P2Keys.Action.Ok);
                            if (Time.realtimeSinceStartup >= _bossNextShotAt)
                            {
                                P2Keys.Fake.Add(P2Keys.Action.Fire);
                                _bossNextShotAt = Time.realtimeSinceStartup + 1.1f;
                            }
                        }
                    }
                    else
                    {
                        ClearFakeInputs();
                        var hpAfter = bossAi != null ? bossAi.HP : -1f;
                        if (!_bossTargetP2Ok && bossAi != null && p1 != null && p2 != null)
                        {
                            var saved = p2.transform.position;
                            p2.transform.position = bossAi.transform.position + new Vector3(-2.5f, 0f, 0f);
                            BossCoop.RetargetNow();
                            _bossTargetP2Ok = bossAi.Target == p2.transform;
                            p2.transform.position = saved;
                        }
                        var hurtStuck = p2 != null && p2.characterAnimator != null &&
                            p2.characterAnimator.GetCurrentAnimatorStateInfo(0).IsName("Hit") && !p2.IsHurtFreeze;
                        var ok = BossCoop.InBossFight && _bossInvSyncOk && _bossTargetP2Ok && !hurtStuck;
                        Result(ok, "Scenario 6: Boss #3 Helicoprion (Boss_009)",
                            $"inBoss={BossCoop.InBossFight} invSync={_bossInvSyncOk} targetP2={_bossTargetP2Ok} bossHP={_bossHpBefore:F0}->{hpAfter:F0} p2Moved={_p2AccumMove:F2}m hurtStuck={hurtStuck}");
                        Next(70, "BOSS & JUNGLE LIVE SUITE COMPLETE", $"Verdict: {_pass} PASS, {_fail} FAIL (closing in 5s...)");
                    }
                    break;
                }

                // =============================================================
                // FINISH
                // =============================================================
                case 70:
                    if (age > 5.0f)
                    {
                        var verdict = _fail == 0 ? "PASS" : "FAIL";
                        Log($"BOSS & JUNGLE RESULT: {verdict} - {_pass} pass, {_fail} fail");
                        Plugin.Logger.LogInfo($"BossJungleTest finished: {verdict} ({_pass} pass, {_fail} fail)");
                        _running = false;
                        ClearFakeInputs();
                        if (_autoQuit != null && _autoQuit.Value)
                            Application.Quit();
                    }
                    break;
            }
        }
        catch (Exception e)
        {
            Result(false, $"Stage {_stage} exception", e.Message);
            Next(70, "BOSS & JUNGLE SUITE ABORTED", $"Exception at stage {_stage}: {e.Message}");
        }
    }

    private static SABaseFishSystem FindActiveBossAI()
    {
        try
        {
            if (BossScene.Current != null && BossScene.Current.Boss != null)
            {
                var ai = BossScene.Current.Boss.GetComponent<SABaseFishSystem>()
                    ?? BossScene.Current.Boss.GetComponentInChildren<SABaseFishSystem>(true);
                if (ai != null)
                    return ai;
            }
            foreach (var ai in Object.FindObjectsByType<SABaseFishSystem>(FindObjectsSortMode.None))
            {
                if (ai != null && ai.gameObject.activeInHierarchy && !ai.IsDead())
                    return ai;
            }
        }
        catch { }
        return null;
    }

    private static void KeepDiversAlive(PlayerCharacter p1, PlayerCharacter p2)
    {
        try
        {
            if (p1?.BreathHandler != null && p1.BreathHandler.HP < p1.BreathHandler.MaxHP * 0.4f)
                p1.BreathHandler.HP = p1.BreathHandler.MaxHP;
            if (p2?.BreathHandler != null && p2.BreathHandler.HP < p2.BreathHandler.MaxHP * 0.4f)
                p2.BreathHandler.HP = p2.BreathHandler.MaxHP;
        }
        catch { }
    }

    private static void DriveDir(Vector2 dir)
    {
        if (dir.x > 0.35f) P2Keys.Fake.Add(P2Keys.Action.Right);
        else if (dir.x < -0.35f) P2Keys.Fake.Add(P2Keys.Action.Left);
        if (dir.y > 0.35f) P2Keys.Fake.Add(P2Keys.Action.Up);
        else if (dir.y < -0.35f) P2Keys.Fake.Add(P2Keys.Action.Down);
    }

    private static bool VerifyP1CameraIsolatedFromP2(PlayerCharacter p1, PlayerCharacter p2, out string detail)
    {
        detail = "camIso=skip";
        if (p1 == null || p2 == null || !SplitScreenCamera.Active || !Singleton<global::CameraManager>.hasInstance)
            return false;
        var camMgr = Singleton<global::CameraManager>.Instance;
        if (camMgr == null)
            return false;
        GameObject farTarget = null;
        var savedP2Pos = p2.transform.position;
        try
        {
            // Place P2 20m away from P1 and simulate P2 harpoon fish-hook AddSecondTarget,
            // StartDummyCameraTarget, and P2 aim/fight Zoom calls.
            var farPos = p1.transform.position + new Vector3(20f, 0f, 0f);
            p2.transform.position = farPos;
            farTarget = new GameObject("CoopTestP2FarFish");
            farTarget.transform.position = farPos + new Vector3(2f, 0f, 0f);

            var secBefore = camMgr.SecondTargetTransform;
            var zoomBefore = camMgr.isZoom;
            camMgr.AddSecondTarget(farTarget.transform);
            var secBlocked = camMgr.SecondTargetTransform == secBefore;

            camMgr.StartDummyCameraTarget(farPos);
            var dummyBlocked = !camMgr.m_IsDummyTarget;

            p2.StartActionAimZoom();
            p2.AimZoomAndDampingTime();
            p2.FightZoomAndDampingTime();
            var zoomBlocked = camMgr.isZoom == zoomBefore;

            detail = $"camIso(sec={secBlocked},dummy={dummyBlocked},zoom={zoomBlocked})";
            return secBlocked && dummyBlocked && zoomBlocked;
        }
        catch (Exception e)
        {
            detail = $"camIso=err({e.Message})";
            return false;
        }
        finally
        {
            p2.transform.position = savedP2Pos;
            if (farTarget != null)
                try { Object.Destroy(farTarget); } catch { }
        }
    }

    private static bool CheckRectOnRight(RectTransform rt, out float minX, out float maxX)
    {
        minX = maxX = -1f;
        if (rt == null || Screen.width <= 0)
            return false;
        try
        {
            var canvas = rt.GetComponentInParent<Canvas>()?.rootCanvas;
            var cam = canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
            var corners = new Vector3[4];
            rt.GetWorldCorners(corners);
            var a = RectTransformUtility.WorldToScreenPoint(cam, corners[0]);
            var b = RectTransformUtility.WorldToScreenPoint(cam, corners[2]);
            minX = Mathf.Min(a.x, b.x) / Screen.width;
            maxX = Mathf.Max(a.x, b.x) / Screen.width;
            return minX >= 0.50f && maxX <= 1.005f;
        }
        catch
        {
            return false;
        }
    }

    internal static void Draw()
    {
        if (!_running && string.IsNullOrEmpty(_bannerTitle))
            return;
        if (!_running && _stage != 70)
            return;

        _bannerStyle ??= CoopOverlay.DarkBox(16, TextAnchor.MiddleCenter);
        var scoreColor = _fail == 0 ? "#8DFF9A" : "#FF8A8A";
        var msg = $"<color=#FFD27F><b>{_bannerTitle}</b></color>   <color={scoreColor}>[{_pass} PASS / {_fail} FAIL]</color>\n{_bannerDetail}";
        var content = new GUIContent(msg);
        var size = _bannerStyle.CalcSize(content);
        var w = Mathf.Min(Screen.width - 40f, Mathf.Max(560f, size.x + 28f));
        var h = size.y + 14f;
        GUI.Box(new Rect((Screen.width - w) * 0.5f, 14f, w, h), content, _bannerStyle);
    }
}
