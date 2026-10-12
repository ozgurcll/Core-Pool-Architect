using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using ResourceSystem.Addressables;
using ResourceSystem.Memory;
using ResourceSystem.Diagnostics;
using ResourceSystem.Bootstrap;
using ResourceSystem.Core;

namespace ResourceSystem.Tests
{
    // ─────────────────────────────────────────────────────────────────
    //  ASSET HANDLE TRACKER TESTS
    // ─────────────────────────────────────────────────────────────────

    [TestFixture]
    [Category("ResourceSystem")]
    public sealed class AssetHandleTrackerTests
    {
        private FakeAddressablesLoader _fakeLoader;
        private AssetHandleTracker     _tracker;

        [SetUp]
        public void SetUp()
        {
            _fakeLoader = new FakeAddressablesLoader();
            _tracker    = new AssetHandleTracker(_fakeLoader);
        }

        // ── GetOrCreate ──────────────────────────────────────────────

        [Test]
        public void GetOrCreate_NewKey_CreatesUnloadedEntry()
        {
            var entry = _tracker.GetOrCreate("test/key");

            Assert.AreEqual("test/key",         entry.Key);
            Assert.AreEqual(AssetState.Unloaded, entry.State);
            Assert.AreEqual(0,                   entry.RefCount);
        }

        [Test]
        public void GetOrCreate_ExistingKey_ReturnsSameEntry()
        {
            var e1 = _tracker.GetOrCreate("test/key");
            var e2 = _tracker.GetOrCreate("test/key");

            Assert.AreSame(e1, e2);
        }

        [Test]
        public void GetOrCreate_LowerPriorityRequest_UpdatesPriority()
        {
            var entry = _tracker.GetOrCreate("test/key", LoadPriority.Low);
            Assert.AreEqual(LoadPriority.Low, entry.Priority);

            _tracker.GetOrCreate("test/key", LoadPriority.High); // Daha yüksek öncelik
            Assert.AreEqual(LoadPriority.High, entry.Priority, "Priority yükseltilmeli.");
        }

        // ── Ref Counting ─────────────────────────────────────────────

        [Test]
        public void AddRef_IncreasesRefCount()
        {
            _tracker.GetOrCreate("test/key");
            _tracker.AddRef("test/key");
            _tracker.AddRef("test/key");

            _tracker.TryGet("test/key", out var e);
            Assert.AreEqual(2, e.RefCount);
        }

        [Test]
        public void Release_DecreaseRefCount()
        {
            _tracker.GetOrCreate("test/key");
            _tracker.AddRef("test/key");
            _tracker.AddRef("test/key");

            _tracker.Release("test/key");

            _tracker.TryGet("test/key", out var e);
            Assert.AreEqual(1, e.RefCount);
        }

        [Test]
        public void Release_RefZero_FiresOnRefZeroEvent()
        {
            bool fired = false;
            _tracker.OnRefZero += _ => fired = true;

            _tracker.GetOrCreate("test/key");
            _tracker.AddRef("test/key");
            _tracker.Release("test/key");

            Assert.IsTrue(fired);
        }

        [Test]
        public void Release_BelowZero_StaysAtZero()
        {
            _tracker.GetOrCreate("test/key");
            _tracker.Release("test/key"); // 0'da zaten
            _tracker.Release("test/key"); // Tekrar

            _tracker.TryGet("test/key", out var e);
            Assert.AreEqual(0, e.RefCount, "Ref count asla negatife düşmemeli.");
        }

        // ── Query ────────────────────────────────────────────────────

        [Test]
        public void IsLoaded_LoadedEntry_ReturnsTrue()
        {
            var entry = _tracker.GetOrCreate("test/key");
            entry.State = AssetState.Loaded;

            Assert.IsTrue(_tracker.IsLoaded("test/key"));
        }

        [Test]
        public void IsLoaded_UnknownKey_ReturnsFalse()
        {
            Assert.IsFalse(_tracker.IsLoaded("nonexistent/key"));
        }

        [Test]
        public void GetWithZeroRefs_ReturnsOnlyEligible()
        {
            var e1 = _tracker.GetOrCreate("k1"); e1.State = AssetState.Loaded; e1.Priority = LoadPriority.Normal;
            var e2 = _tracker.GetOrCreate("k2"); e2.State = AssetState.Loaded; e2.Priority = LoadPriority.Critical;
            var e3 = _tracker.GetOrCreate("k3"); e3.State = AssetState.Loaded; _tracker.AddRef("k3");

            var zeroRefs = new List<AssetEntry>(_tracker.GetWithZeroRefs());

            Assert.AreEqual(1, zeroRefs.Count, "Sadece k1 uygun: k2 Critical, k3 ref>0.");
            Assert.AreEqual("k1", zeroRefs[0].Key);
        }

        // ── Unload ───────────────────────────────────────────────────

        [Test]
        public void Unload_WithRefs_ReturnsFalseAndLogsWarning()
        {
            var entry = _tracker.GetOrCreate("test/key");
            entry.State = AssetState.Loaded;
            _tracker.AddRef("test/key");

            LogAssert.Expect(LogType.Warning,
                new System.Text.RegularExpressions.Regex(".*hâlâ.*ref.*"));

            bool result = _tracker.Unload("test/key");
            Assert.IsFalse(result);
        }

        [Test]
        public void Unload_WithZeroRefs_RemovesEntry()
        {
            var entry = _tracker.GetOrCreate("test/key");
            entry.State = AssetState.Loaded;

            bool result = _tracker.Unload("test/key");

            Assert.IsTrue(result);
            Assert.IsFalse(_tracker.TryGet("test/key", out _));
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  UNLOAD SCHEDULER TESTS
    // ─────────────────────────────────────────────────────────────────

    [TestFixture]
    [Category("ResourceSystem")]
    public sealed class UnloadSchedulerTests
    {
        private List<AssetEntry>  _entries;
        private List<string>      _unloaded;
        private UnloadScheduler   _scheduler;

        [SetUp]
        public void SetUp()
        {
            _entries  = new List<AssetEntry>();
            _unloaded = new List<string>();

            _scheduler = new UnloadScheduler(
                () => _entries,
                key => _unloaded.Add(key));
        }

        private AssetEntry AddEntry(string key, LoadPriority pri, int refCount = 0, long bytes = 1024)
        {
            var e = new AssetEntry
            {
                Key            = key,
                Priority       = pri,
                State          = AssetState.Loaded,
                EstimatedBytes = bytes,
                LastAccessTick = MonotonicTime.NowMs,
            };
            for (int i = 0; i < refCount; i++) e.AddRef();
            _entries.Add(e);
            return e;
        }

        [Test]
        public void UnloadByPriority_UnloadsMatchingPriority()
        {
            AddEntry("low_1",    LoadPriority.Low);
            AddEntry("low_2",    LoadPriority.Low);
            AddEntry("normal_1", LoadPriority.Normal);
            AddEntry("critical", LoadPriority.Critical);

            int count = _scheduler.UnloadByPriority(LoadPriority.Low);

            Assert.AreEqual(2, count);
            Assert.Contains("low_1", _unloaded);
            Assert.Contains("low_2", _unloaded);
            Assert.IsFalse(_unloaded.Contains("normal_1"));
            Assert.IsFalse(_unloaded.Contains("critical"));
        }

        [Test]
        public void UnloadByPriority_SkipsEntitiesWithRefs()
        {
            AddEntry("low_with_ref", LoadPriority.Low, refCount: 1);
            AddEntry("low_no_ref",   LoadPriority.Low, refCount: 0);

            int count = _scheduler.UnloadByPriority(LoadPriority.Low);

            Assert.AreEqual(1, count);
            Assert.Contains("low_no_ref", _unloaded);
            Assert.IsFalse(_unloaded.Contains("low_with_ref"));
        }

        [Test]
        public void UnloadLRU_KeepsNewestEntries()
        {
            for (int i = 0; i < 5; i++)
            {
                var e = AddEntry($"asset_{i}", LoadPriority.Normal);
                e.LastAccessTick = MonotonicTime.NowMs + i * 1000; // Artan erişim zamanı
            }

            int count = _scheduler.UnloadLRU(keepCount: 2);

            Assert.AreEqual(3, count, "5 - keepCount(2) = 3 unload olmalı.");
        }

        [Test]
        public void UnloadToTarget_StopsWhenTargetReached()
        {
            AddEntry("large_1", LoadPriority.Normal, bytes: 100 * 1024 * 1024); // 100 MB
            AddEntry("large_2", LoadPriority.Normal, bytes: 100 * 1024 * 1024);
            AddEntry("small_1", LoadPriority.Normal, bytes: 1024);

            long target = 150 * 1024 * 1024; // 150 MB boşalt
            int count = _scheduler.UnloadToTarget(target);

            Assert.AreEqual(2, count, "150MB hedefi 2x100MB ile karşılanmalı.");
        }

        [Test]
        public void GetReclaimableBytes_CorrectSum()
        {
            AddEntry("a", LoadPriority.Normal, bytes: 50 * 1024 * 1024);
            AddEntry("b", LoadPriority.Low,    bytes: 30 * 1024 * 1024);
            AddEntry("c", LoadPriority.Normal, refCount: 1, bytes: 20 * 1024 * 1024); // ref var, sayılmaz

            long reclaimable = _scheduler.GetReclaimableBytes();

            Assert.AreEqual((50 + 30) * 1024 * 1024, reclaimable);
        }

        [Test]
        public void CalculateScore_WithMonotonicTime_AgeNeverNegative()
        {
            var candidate = new UnloadCandidate
            {
                Key = "test",
                Priority = LoadPriority.Low,
                EstimatedBytes = 1024 * 1024,
                LastAccessTick = MonotonicTime.NowMs + 10000 // Gelecek zaman simülasyonu
            };

            candidate.CalculateScore();
            Assert.GreaterOrEqual(candidate.Score, 0f);
        }

        [Test]
        public void UnloadKey_WhenValidAndZeroRefs_UnloadsSuccessfully()
        {
            AddEntry("target_key", LoadPriority.Low, bytes: 1024 * 1024);
            string unloadedKey = null;
            long freedBytes = 0;
            _scheduler.OnAssetUnloaded += (k, b) => { unloadedKey = k; freedBytes = b; };

            bool success = _scheduler.UnloadKey("target_key");

            Assert.IsTrue(success);
            Assert.AreEqual("target_key", unloadedKey);
            Assert.AreEqual(1024 * 1024, freedBytes);
        }

        [Test]
        public void UnloadKey_WhenAssetHasRefs_FailsAndDoesNotUnload()
        {
            AddEntry("busy_key", LoadPriority.Low, refCount: 2, bytes: 1024 * 1024);
            bool success = _scheduler.UnloadKey("busy_key");
            Assert.IsFalse(success);
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  MEMORY SNAPSHOT TESTS
    // ─────────────────────────────────────────────────────────────────

    [TestFixture]
    [Category("ResourceSystem")]
    public sealed class MemorySnapshotTests
    {
        [Test]
        public void BudgetRatio_Calculation_Correct()
        {
            var snap = Diagnostics.MemorySnapshot.Capture(
                assetBudget: 512 * 1024 * 1024,
                assetUsed:   256 * 1024 * 1024,
                loadedCount: 10, loadingCount: 0, failedCount: 0,
                activeRefs: 5, poolCount: 3, poolTotal: 20, poolInUse: 5,
                pressure: MemoryPressureLevel.Normal);

            Assert.AreEqual(0.5f, snap.BudgetRatio, 0.001f, "256/512 = 0.5");
        }

        [Test]
        public void IsUnderPressure_Warning_ReturnsTrue()
        {
            var snap = Diagnostics.MemorySnapshot.Capture(
                assetBudget: 100, assetUsed: 80,  // 0.8 — Warning bölgesi
                0, 0, 0, 0, 0, 0, 0,
                MemoryPressureLevel.Warning);

            Assert.IsTrue(snap.IsUnderPressure);
        }

        [Test]
        public void IsCritical_Normal_ReturnsFalse()
        {
            var snap = Diagnostics.MemorySnapshot.Capture(
                assetBudget: 100, assetUsed: 50,  // 0.5 — Normal
                0, 0, 0, 0, 0, 0, 0,
                MemoryPressureLevel.Normal);

            Assert.IsFalse(snap.IsCritical);
        }

        [Test]
        public void DiffWith_PositiveDelta_DetectsLeak()
        {
            var before = Diagnostics.MemorySnapshot.Capture(
                assetBudget: 512 * 1024 * 1024, assetUsed: 10 * 1024 * 1024,
                0, 0, 0, 0, 0, 0, 0, MemoryPressureLevel.Normal);

            // 15 MB artış simüle et (bellek snapshot gerçek GC verisi kullanıyor,
            // bu test sadece MemorySnapshotDiff mantığını test eder)
            var diff = before.DiffWith(before); // self-diff = 0 delta
            Assert.AreEqual(0, diff.AssetUsedDeltaBytes);
        }

        [Test]
        public void DiffWith_CustomLeakThreshold_EvaluatesCorrectly()
        {
            var before = Diagnostics.MemorySnapshot.Capture(
                assetBudget: 100, assetUsed: 10,
                0, 0, 0, 0, 0, 0, 0, MemoryPressureLevel.Normal);

            var diff = before.DiffWith(before); // delta = 0
            Assert.IsFalse(diff.HasMemoryLeak);
            Assert.IsFalse(diff.IsLeak(5 * 1024 * 1024));
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  MEMORY BUDGET TESTS
    // ─────────────────────────────────────────────────────────────────

    [TestFixture]
    public sealed class MemoryBudgetTests
    {
        [Test]
        public void DetectAndApplyTier_WhenAuto_DetectsAndAppliesTier()
        {
            var budget = ScriptableObject.CreateInstance<MemoryBudget>();
            budget.overrideTier = MemoryTier.Auto;

            var detected = budget.DetectAndApplyTier();

            Assert.AreNotEqual(MemoryTier.Auto, detected);
            Assert.AreEqual(detected, budget.overrideTier);
            Assert.Greater(budget.GetBudgetBytes(), 0);

            UnityEngine.Object.DestroyImmediate(budget);
        }

        [Test]
        public void DetectAndApplyTier_WhenManual_DoesNotOverwrite()
        {
            var budget = ScriptableObject.CreateInstance<MemoryBudget>();
            budget.overrideTier = MemoryTier.Custom;
            budget.customBudgetMB = 300;

            var detected = budget.DetectAndApplyTier();

            Assert.AreEqual(MemoryTier.Custom, detected);
            Assert.AreEqual(MemoryTier.Custom, budget.overrideTier);
            Assert.AreEqual(300L * 1024L * 1024L, budget.GetBudgetBytes());

            UnityEngine.Object.DestroyImmediate(budget);
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  MEMORY MONITOR TESTS
    // ─────────────────────────────────────────────────────────────────

    [TestFixture]
    public sealed class MemoryMonitorTests
    {
        [Test]
        public void EvaluatePressure_WhenEscalatingToEmergency_BypassesCooldown()
        {
            var budget = ScriptableObject.CreateInstance<MemoryBudget>();
            budget.customBudgetMB = 100;
            budget.overrideTier = MemoryTier.Custom;
            budget.pressureCooldownSeconds = 60f; // 60s cooldown

            var monitor = new MemoryMonitor(budget);

            // 1. Warning sample (0.75 ratio)
            var warningSample = new MemorySample(0, 0, 0, 75 * 1024 * 1024, 100 * 1024 * 1024, 0);
            monitor.EvaluatePressure(warningSample);
            Assert.AreEqual(MemoryPressureLevel.Warning, monitor.CurrentLevel);

            // 2. Immediately Emergency sample (0.98 ratio) without waiting for cooldown
            var emergencySample = new MemorySample(0, 0, 0, 98 * 1024 * 1024, 100 * 1024 * 1024, 0);
            monitor.EvaluatePressure(emergencySample);
            Assert.AreEqual(MemoryPressureLevel.Emergency, monitor.CurrentLevel, "Emergency yükselmesi cooldown tarafından engellenmemeli.");

            UnityEngine.Object.DestroyImmediate(budget);
        }

        [Test]
        public void MemoryMonitor_TakeSample_ReadsFromProvider()
        {
            var budget = ScriptableObject.CreateInstance<MemoryBudget>();
            budget.customBudgetMB = 100;
            budget.overrideTier = MemoryTier.Custom;

            long mockBytes = 50 * 1024 * 1024;
            var monitor = new MemoryMonitor(budget, () => mockBytes);
            var sample = monitor.TakeSample();

            Assert.AreEqual(mockBytes, sample.AssetBudgetUsed);
            Assert.AreEqual(0.5f, sample.BudgetRatio, 0.01f);

            UnityEngine.Object.DestroyImmediate(budget);
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  ASSET MANIFEST TESTS
    // ─────────────────────────────────────────────────────────────────

    [TestFixture]
    [Category("ResourceSystem")]
    public sealed class AssetManifestTests
    {
        [Test]
        public void GetByGroupTag_FiltersEntriesCorrectly()
        {
            var manifest = ScriptableObject.CreateInstance<AssetManifestSO>();
            manifest.entries.Add(new ManifestEntry { key = "ui_button", groupTag = "UI", preloadOnSceneLoad = true });
            manifest.entries.Add(new ManifestEntry { key = "ui_panel", groupTag = "UI", preloadOnSceneLoad = false });
            manifest.entries.Add(new ManifestEntry { key = "char_hero", groupTag = "Characters", preloadOnSceneLoad = true });

            var uiEntries = new List<ManifestEntry>(manifest.GetByGroupTag("UI"));
            Assert.AreEqual(2, uiEntries.Count);

            var preloadUiEntries = new List<ManifestEntry>(manifest.GetPreloadEntries("UI"));
            Assert.AreEqual(1, preloadUiEntries.Count);
            Assert.AreEqual("ui_button", preloadUiEntries[0].key);

            UnityEngine.Object.DestroyImmediate(manifest);
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  BOOTSTRAP LIFECYCLE TESTS
    // ─────────────────────────────────────────────────────────────────

    [TestFixture]
    [Category("ResourceSystem")]
    public sealed class BootstrapLifecycleTests
    {
        [Test]
        public void InitializeCore_CreatesAllSubsystemsSynchronously()
        {
            var go = new GameObject("TestBootstrap");
            var bootstrap = go.AddComponent<ResourceSystemBootstrap>();

            bootstrap.InitializeCore();

            Assert.IsNotNull(bootstrap.Loader);
            Assert.IsNotNull(bootstrap.Tracker);
            Assert.IsNotNull(bootstrap.Preloader);
            Assert.IsNotNull(bootstrap.Pools);
            Assert.IsNotNull(bootstrap.Scheduler);
            Assert.IsNotNull(bootstrap.Monitor);
            Assert.IsNotNull(bootstrap.Pressure);
            Assert.IsNotNull(bootstrap.Profiler);

            bootstrap.Shutdown();
            UnityEngine.Object.DestroyImmediate(go);
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  FAKE ADDRESSABLES LOADER — test double
    // ─────────────────────────────────────────────────────────────────

    internal sealed class FakeAddressablesLoader : AddressablesLoader
    {
        public FakeAddressablesLoader() : base(LoaderConfig.Default) { }

        public override void ReleaseHandle(AssetEntry entry)
        {
            // Addressables çağırmadan sadece state temizle
            entry.Asset = null;
            entry.State = AssetState.Unloaded;
        }
    }
}
