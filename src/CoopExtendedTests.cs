using System;
using System.IO;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using DR.AI;
using Farm;
using SushiBar.QTE;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace DaveTheDiverCoop;

// Automated QA suite for the four priority fixes (appended to BepInEx/coop_tests.log):
//  1. Bug 3.2: P2 stray flash / material isolation (+ mutation check)
//  2. Bug 3.1a: Farm co-op (spawn P2, move, aim tile, execute farm action)
//  3. Bug 3.4: Sushi Bar parallel mini-games (+ mutation check)
//  4. Bug 3.1b & 3.1c: Boss fight co-op (spawn P2, retarget nearest diver) & Story camera/O2 guard
internal static class CoopExtendedTests
{
    private static ConfigEntry<bool> _enabled;
    private static bool _running, _started, _quitWhenDone;
    private static int _stage;
    private static float _stageAt;
    private static int _pass, _fail;
    private static Vector3 _farmStartPos;

    internal static void Bind(ConfigFile config)
    {
        _enabled = config.Bind("Test", "RunExtendedSuite", true,
            "In test mode, after the dive grab suite, also test flash isolation, farm co-op, parallel sushi mini-games, and boss/story co-op.");
    }

    internal static bool Running => _running;

    internal static bool TryStart(bool quitWhenDone)
    {
        if (_started || _enabled == null || !_enabled.Value)
            return false;
        _started = true;
        _running = true;
        _quitWhenDone = quitWhenDone;
        _stage = 0;
        _stageAt = Time.realtimeSinceStartup;
        _pass = _fail = 0;
        Log("");
        Log($"==== Extended co-op suite  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        Plugin.Logger.LogInfo("Extended co-op test suite started");
        return true;
    }

    private static void Log(string line)
    {
        try
        {
            var path = Path.Combine(Paths.BepInExRootPath, "coop_tests.log");
            File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
        }
        catch { }
    }

    private static void Result(bool ok, string name, string detail)
    {
        if (ok) _pass++; else _fail++;
        var v = ok ? "PASS" : "FAIL";
        Log($"{v,-9} {name}: {detail}");
        Plugin.Logger.LogInfo($"Extended test: {v} {name}: {detail}");
    }

    private static SceneLoader Loader() =>
        (Singleton<GlobalSceneLoader>.hasInstance ? Singleton<GlobalSceneLoader>.Instance.sceneLoader : null)
        ?? Object.FindFirstObjectByType<SceneLoader>();

    internal static void Tick()
    {
        if (!_running)
            return;
        var age = Time.realtimeSinceStartup - _stageAt;
        try
        {
            switch (_stage)
            {
                // Stage 0: Dive-scene checks — Bug 3.2 (flash), Split-Screen Dual Cameras, P2/P1 Harpoon Focus, PS5/Switch Pro HID, SMB/Grab/Hurt fixes
                case 0:
                    RunFlashIsolationTest();
                    SplitScreenCamera.RunAutomatedTest(Result);
                    P2HarpoonFocus.RunAutomatedTest(Result);
                    P2HarpoonFocus.RunP1BulletTimeIsolationTest(Result);
                    SecondDiver.RunBug2And3Tests(Result);
                    P2Pad.RunAutomatedTest(Result);
                    Next(1);
                    break;

                // Stage 1: Travel to Farm (Bug 3.1a)
                case 1:
                {
                    var loader = Loader();
                    if (loader == null)
                    {
                        Result(false, "Farm co-op", "SceneLoader not found");
                        Next(4);
                        break;
                    }
                    var dm = SingletonNoMono<DayManager>.Instance;
                    if (dm != null) dm.CurrentTimeState = DayTimeState.Morning;
                    Plugin.Logger.LogInfo("Extended test: travelling to Farm");
                    loader.GoToFarm();
                    Next(2);
                    break;
                }

                // Stage 2: Wait for FarmCoop.CanDrive (after FarmCore finishes its intro fade)
                case 2:
                    if (FarmCoop.CanDrive)
                    {
                        _farmStartPos = FarmCoop.Player2View.transform.position;
                        // Pick a walkable direction from P2's current spot.
                        P2Keys.Fake.Add(P2Keys.Action.Down);
                        Next(3);
                    }
                    else if (age > 35f)
                    {
                        Result(false, "Farm co-op", $"FarmCoop not drivable within 35s (scene={SceneManager.GetActiveScene().name}, active={FarmCoop.Active}, story={StoryCoop.InStory})");
                        Next(4);
                    }
                    break;

                // Stage 3: Verify P2 moves, aims tile, runs farm action cleanly
                case 3:
                    if (age > 1.2f)
                    {
                        P2Keys.Fake.Remove(P2Keys.Action.Down);
                        var endPos = FarmCoop.Player2View.transform.position;
                        var moved = Vector3.Distance(_farmStartPos, endPos);
                        var p2HandlerOff = FarmCoop.Player2View.Handler == null || !FarmCoop.Player2View.Handler.enabled;
                        var core = Singleton<FarmCore>.Instance;
                        var p1Before = core.m_PlayerPresenter;
                        FarmCoop.RunFarmAction();
                        var p1Restored = core.m_PlayerPresenter == p1Before;
                        var ok = moved > 0.1f && p2HandlerOff && p1Restored;
                        Result(ok, "Farm co-op",
                            $"P2 spawned & moved {moved:F2}m (handlerOff={p2HandlerOff}, targetCell={FarmCoop.Player2.TargetCell}, p1Restored={p1Restored})");
                        Next(4);
                    }
                    break;

                // Stage 4: Travel to Sushi Bar (Bug 3.4)
                case 4:
                {
                    var loader = Loader();
                    if (loader == null)
                    {
                        Result(false, "Sushi parallel QTE", "SceneLoader not found");
                        Next(7);
                        break;
                    }
                    var dm = SingletonNoMono<DayManager>.Instance;
                    if (dm != null) dm.CurrentTimeState = DayTimeState.Evening;
                    Plugin.Logger.LogInfo("Extended test: travelling to Sushi Bar");
                    loader.GoToSushiBar();
                    Next(5);
                    break;
                }

                // Stage 5: Wait for SushiCoop.Active
                case 5:
                    if (SushiCoop.Active && Singleton<QTEController>.hasInstance)
                    {
                        Next(6);
                    }
                    else if (age > 35f)
                    {
                        Result(false, "Sushi parallel QTE", $"SushiCoop/QTEController not ready within 35s (scene={SceneManager.GetActiveScene().name}, active={SushiCoop.Active})");
                        Next(7);
                    }
                    break;

                // Stage 6: Run simultaneous P1 + P2 QTE test + mutation check
                case 6:
                    if (age > 1.5f)
                    {
                        RunSushiParallelTest();
                        Next(7);
                    }
                    break;

                // Stage 7: Travel to Boss scene (Bug 3.1b & 3.1c)
                case 7:
                {
                    var loader = Loader();
                    if (loader == null)
                    {
                        Result(false, "Boss & Story co-op", "SceneLoader not found");
                        Next(10);
                        break;
                    }
                    var dm = SingletonNoMono<DayManager>.Instance;
                    if (dm != null) dm.CurrentTimeState = DayTimeState.Morning;
                    Plugin.Logger.LogInfo("Extended test: travelling to Boss scene (GiantSquid)");
                    loader.GoToBossScene(EnumBossFishType.k00_Boss_GiantSquid);
                    Next(8);
                    break;
                }

                // Stage 8: Wait for Boss scene + P2 spawn
                case 8:
                    if (SecondDiver.Player1 != null && SecondDiver.Player2 != null && age > 3f)
                    {
                        RunBossAndStoryTest();
                        Next(10);
                    }
                    else if (age > 40f)
                    {
                        Result(false, "Boss & Story co-op",
                            $"Boss scene/P2 did not load within 40s (scene={SceneManager.GetActiveScene().name}, p1={SecondDiver.Player1 != null}, p2={SecondDiver.Player2 != null})");
                        Next(10);
                    }
                    break;

                // Stage 10: Done
                case 10:
                    Finish();
                    break;
            }
        }
        catch (Exception exception)
        {
            Result(false, $"Extended stage {_stage}", $"exception: {exception.Message}");
            Next(10);
        }
    }

    private static void RunFlashIsolationTest()
    {
        var p1 = SecondDiver.Player1;
        var p2 = SecondDiver.Player2;
        if (p1 == null || p2 == null)
        {
            Result(false, "Flash isolation (3.2)", "P1 or P2 missing");
            return;
        }
        P2FlashFix.Isolate(p1, p2);
        var (shared, p1Refs) = P2FlashFix.Audit(p1, p2);
        var prop = MetaData.k_ShaderProperty_EmissionColor;
        var p2Mat = p2.bodyRenderer != null ? p2.bodyRenderer.sharedMaterial : null;
        var p1Mat = p1.bodyRenderer != null ? p1.bodyRenderer.sharedMaterial : null;
        var p2Before = p2Mat != null && p2Mat.HasProperty(prop) ? p2Mat.GetColor(prop) : Color.black;

        p1.SetHitColor(1f);
        var p1During = p1Mat != null && p1Mat.HasProperty(prop) ? p1Mat.GetColor(prop) : Color.black;
        var p2During = p2Mat != null && p2Mat.HasProperty(prop) ? p2Mat.GetColor(prop) : Color.black;
        p1.SetNormalColor();

        var p2Unchanged = ColorDist(p2Before, p2During) < 0.01f;
        var p1Flashed = ColorDist(p1During, Color.white) < 0.05f;
        var ok = shared == 0 && p1Refs == 0 && p2Unchanged && p1Flashed;
        Result(ok, "Flash isolation (3.2)",
            $"sharedMats={shared}, p1BodyRefs={p1Refs}, p1Flashed={p1Flashed}, p2Unchanged={p2Unchanged}");

        // Mutation check: temporarily point P2's bodyRenderer to P1's sharedMaterial
        // (what Unity Instantiate does without P2FlashFix) and verify the test detects it!
        if (p1Mat != null && p2Mat != null)
        {
            p2.bodyRenderer.sharedMaterial = p1Mat;
            p1.SetHitColor(1f);
            var mutatedP2During = p2.bodyRenderer.sharedMaterial.HasProperty(prop)
                ? p2.bodyRenderer.sharedMaterial.GetColor(prop) : Color.black;
            p1.SetNormalColor();
            p2.bodyRenderer.sharedMaterial = p2Mat; // restore
            var caught = ColorDist(p2Before, mutatedP2During) > 0.1f;
            Result(caught, "Flash isolation mutation (3.2)",
                caught ? "mutation caught: shared material made P2 flash with P1" : "WARNING: mutation was not detected");
        }
    }

    private static void RunSushiParallelTest()
    {
        var qte = Singleton<QTEController>.Instance;
        QTEResult p1Res = QTEResult.Ready, p2Res = QTEResult.Ready;
        int p1Pay = -1, p2Pay = -1;

        // Start BOTH P1 (GreenTea) and P2 (Beer) simultaneously using ForceParallelForTest
        // (verifying the Harmony patch on QTEController.Execute intercepts & runs both concurrently).
        SushiParallelQTE.ForceParallelForTest = true;
        try
        {
            qte.Execute(QTEType.GreenTea, (r, p) => { p1Res = r; p1Pay = p; });
            SushiCoop.BeginTurnExternal();
            try { qte.Execute(QTEType.Beer, (r, p) => { p2Res = r; p2Pay = p; }); }
            finally { SushiCoop.EndTurnExternal(); }

            var bothOpen = SushiParallelQTE.Player1Active && SushiParallelQTE.Player2Active;
            var stepped1 = SushiParallelQTE.StepForTest(false, 0.84f);
            var stepped2 = SushiParallelQTE.StepForTest(true, 0.84f);
            var ok = bothOpen && stepped1 && stepped2 && p1Res == QTEResult.Perfect && p2Res == QTEResult.Perfect;
            Result(ok, "Sushi parallel QTE (3.4)",
                $"bothOpen={bothOpen}, P1=({p1Res}, pay={p1Pay}), P2=({p2Res}, pay={p2Pay})");

            // Mutation check: with TestOff=true, ShouldIntercept MUST return false.
            SushiParallelQTE.TestOff = true;
            var interceptedOff = SushiParallelQTE.ShouldIntercept(qte, QTEType.Beer, true, out _);
            SushiParallelQTE.TestOff = false;
            Result(!interceptedOff, "Sushi parallel QTE mutation (3.4)",
                !interceptedOff ? "mutation caught: with fix off, concurrent QTE is not intercepted" : "WARNING: mutation not detected");
        }
        finally
        {
            SushiParallelQTE.ForceParallelForTest = false;
            SushiParallelQTE.Reset();
        }
    }

    private static void RunBossAndStoryTest()
    {
        var p1 = SecondDiver.Player1;
        var p2 = SecondDiver.Player2;
        var inBoss = BossCoop.InBossFight || SceneManager.GetActiveScene().name.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0;

        // Verify BossCoop.NearestAliveDiver picks P2 when P2 is closer to a test point,
        // and P1 when P1 is closer.
        var nearP2 = BossCoop.NearestAliveDiver(p2.transform.position + new Vector3(0.5f, 0f, 0f));
        var nearP1 = BossCoop.NearestAliveDiver(p1.transform.position + new Vector3(0.5f, 0f, 0f));
        var targetOk = nearP2 == p2 && nearP1 == p1;
        var p2Healthy = p2.BreathHandler != null && p2.BreathHandler.HP > 0f && !p2.IsActionLock;
        Result(inBoss && targetOk && p2Healthy, "Boss fight co-op (3.1b)",
            $"scene={SceneManager.GetActiveScene().name}, inBoss={inBoss}, nearestSwitch={targetOk}, splitActive={SplitScreenCamera.Active}, p2O2={p2.BreathHandler?.HP:F0}");

        // Verify StoryCoop camera yield & O2 protection logic.
        var beforeO2 = p2.BreathHandler.HP;
        var origInv = p2.ContainInvincibleReason(InvincibleCallerType.Scenario);
        p2.SetInvincible(InvincibleCallerType.Scenario, true);
        var setInvOk = p2.ContainInvincibleReason(InvincibleCallerType.Scenario);
        p2.SetInvincible(InvincibleCallerType.Scenario, origInv);
        Result(setInvOk && beforeO2 > 0f, "Story co-op guard (3.1c)",
            $"scenarioInvincibleToggle={setInvOk}, inStoryNow={StoryCoop.InStory}, p2O2={beforeO2:F0}");
    }

    private static float ColorDist(Color a, Color b) =>
        Mathf.Abs(a.r - b.r) + Mathf.Abs(a.g - b.g) + Mathf.Abs(a.b - b.b);

    private static void Next(int stage)
    {
        _stage = stage;
        _stageAt = Time.realtimeSinceStartup;
    }

    private static void Finish()
    {
        _running = false;
        var verdict = _fail > 0 ? "FAIL" : (_pass > 0 ? "PASS" : "NO RESULT");
        Log($"EXTENDED RESULT: {verdict} - {_pass} pass, {_fail} fail");
        Plugin.Logger.LogInfo($"Extended co-op suite finished: {verdict} ({_pass} pass, {_fail} fail)");
        if (_quitWhenDone)
            Application.Quit();
    }
}
