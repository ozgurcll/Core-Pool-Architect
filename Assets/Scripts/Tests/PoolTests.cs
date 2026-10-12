using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using ResourceSystem.Core;
using ResourceSystem.Diagnostics;

namespace ResourceSystem.Tests
{
    // ─────────────────────────────────────────────────────────────────
    //  FAKE POOLABLE — test stub
    // ─────────────────────────────────────────────────────────────────

    internal sealed class FakePoolable : MonoBehaviour, IPoolable
    {
        public bool IsValid { get; set; } = true;
        public int SpawnCount { get; private set; }
        public int DespawnCount { get; private set; }
        public bool WasSpawned => SpawnCount > 0;

        public void OnSpawn() => SpawnCount++;
        public void OnDespawn() => DespawnCount++;

        public void Reset()
        {
            SpawnCount = 0;
            DespawnCount = 0;
            IsValid = true;
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  POOL TESTS
    // ─────────────────────────────────────────────────────────────────

    [TestFixture]
    [Category("ResourceSystem")]
    public sealed class PoolTests
    {
        private GameObject _prefabGO;
        private FakePoolable _prefab;
        private Transform _parent;
        private GenericObjectPool<FakePoolable> _pool;

        // ── Setup / Teardown ─────────────────────────────────────────

        [SetUp]
        public void SetUp()
        {
            _prefabGO = new GameObject("TestPrefab");
            _prefab = _prefabGO.AddComponent<FakePoolable>();

            _parent = new GameObject("PoolParent").transform;

            // Yeni kod:
            var config = PoolConfig.Default;
            config.initialSize = 5;
            config.maxSize = 10;
            _pool = new GenericObjectPool<FakePoolable>(
                _prefab,
                _parent,
                config,
                "TestPool");
        }

        [TearDown]
        public void TearDown()
        {
            _pool?.Dispose();
            if (_prefabGO != null) UnityEngine.Object.DestroyImmediate(_prefabGO);
            if (_parent != null) UnityEngine.Object.DestroyImmediate(_parent.gameObject);
        }

        // ─────────────────────────────────────────────────────────────
        //  CONSTRUCTION
        // ─────────────────────────────────────────────────────────────

        [Test]
        public void Constructor_NullPrefab_ThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() =>
                new GenericObjectPool<FakePoolable>(null));
        }

        [Test]
        public void Constructor_ValidPrefab_InitializesEmpty()
        {
            Assert.AreEqual(0, _pool.AvailableCount);
            Assert.AreEqual(0, _pool.InUseCount);
            Assert.IsFalse(_pool.PreloadComplete);
        }

        // ─────────────────────────────────────────────────────────────
        //  PRELOAD
        // ─────────────────────────────────────────────────────────────

        [UnityTest]
        public IEnumerator PreloadAsync_FillsPool()
        {
            bool done = false;
            _ = PreloadAndSetFlag();
            async Task PreloadAndSetFlag()
            {
                await _pool.PreloadAsync();
                done = true;
            }

            yield return new WaitUntil(() => done);

            Assert.AreEqual(5, _pool.AvailableCount);
            Assert.IsTrue(_pool.PreloadComplete);
        }

        [UnityTest]
        public IEnumerator PreloadAsync_CalledTwice_DoesNotDuplicate()
        {
            bool done1 = false, done2 = false;
            _ = T1(); _ = T2();
            async Task T1() { await _pool.PreloadAsync(); done1 = true; }
            async Task T2() { await _pool.PreloadAsync(); done2 = true; }

            yield return new WaitUntil(() => done1 && done2);

            Assert.AreEqual(5, _pool.AvailableCount, "İkinci preload obje eklememiş olmalı.");
        }

        // ─────────────────────────────────────────────────────────────
        //  GET
        // ─────────────────────────────────────────────────────────────

        [Test]
        public void Get_WithSyncFallback_ReturnsValidInstance()
        {
            var obj = _pool.Get();

            Assert.IsNotNull(obj);
            Assert.IsTrue(obj.WasSpawned);
            Assert.AreEqual(1, _pool.InUseCount);
        }

        [Test]
        public void Get_CallsOnSpawn()
        {
            var obj = _pool.Get();
            Assert.AreEqual(1, obj.SpawnCount);
        }

        [Test]
        public void Get_ActivesGameObject()
        {
            var obj = _pool.Get();
            Assert.IsTrue(obj.gameObject.activeSelf);
        }

        [Test]
        public void Get_MultipleObjects_TracksAll()
        {
            var a = _pool.Get();
            var b = _pool.Get();
            var c = _pool.Get();

            Assert.AreEqual(3, _pool.InUseCount);
            Assert.AreNotSame(a, b);
            Assert.AreNotSame(b, c);
        }

        [Test]
        public void Get_BeyondMaxSize_ReturnsNull()
        {
            var items = new List<FakePoolable>();
            for (int i = 0; i < 10; i++)
                items.Add(_pool.Get());

            var overflow = _pool.Get();
            Assert.IsNull(overflow, "maxSize=10'u aşınca null dönmeli.");
        }

        [Test]
        public void Get_AutoExpand_NeverExceedsMaxSize()
        {
            var pool = new GenericObjectPool<FakePoolable>(
                _prefab, _parent,
                new PoolConfig
                {
                    initialSize = 0,
                    maxSize = 6,
                    autoExpand = true,
                    expandStep = 4,
                    createIfEmpty = true,
                    syncFallbackOnGet = false
                },
                "AutoExpandTestPool");

            var items = new List<FakePoolable>();
            for (int i = 0; i < 6; i++)
            {
                var item = pool.Get();
                Assert.IsNotNull(item);
                items.Add(item);
                Assert.LessOrEqual(pool.TotalCount, 6, $"TotalCount {pool.TotalCount} maxSize 6'yı aşmamalı.");
            }

            Assert.AreEqual(6, pool.TotalCount);
            var overflow = pool.Get();
            Assert.IsNull(overflow);
            Assert.AreEqual(6, pool.TotalCount);

            pool.Dispose();
        }

        // ─────────────────────────────────────────────────────────────
        //  RELEASE
        // ─────────────────────────────────────────────────────────────

        [Test]
        public void Release_CallsOnDespawn()
        {
            var obj = _pool.Get();
            _pool.Release(obj);

            Assert.AreEqual(1, obj.DespawnCount);
        }

        [Test]
        public void Release_DeactivatesGameObject()
        {
            var obj = _pool.Get();
            _pool.Release(obj);

            Assert.IsFalse(obj.gameObject.activeSelf);
        }

        [Test]
        public void Release_MovesObjectToAvailable()
        {
            var obj = _pool.Get();
            int availableBeforeRelease = _pool.AvailableCount;
            Assert.AreEqual(1, _pool.InUseCount);

            _pool.Release(obj);

            Assert.AreEqual(0, _pool.InUseCount);
            Assert.AreEqual(availableBeforeRelease + 1, _pool.AvailableCount);
        }

        [Test]
        public void Release_DuplicateRelease_LogsWarning()
        {
            var obj = _pool.Get();
            _pool.Release(obj);

            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex(".*bu havuza ait değil.*"));
            _pool.Release(obj); // İkinci release
        }

        [Test]
        public void Release_ForeignObject_LogsWarning()
        {
            var go = new GameObject("Foreign");
            var foreign = go.AddComponent<FakePoolable>();

            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex(".*bu havuza ait değil.*"));
            _pool.Release(foreign);

            UnityEngine.Object.DestroyImmediate(go);
        }

        // ─────────────────────────────────────────────────────────────
        //  POOL HANDLE
        // ─────────────────────────────────────────────────────────────

        [Test]
        public void GetHandle_DisposeCausesRelease()
        {
            FakePoolable ref_ = null;
            using (var handle = _pool.GetHandle())
            {
                Assert.IsTrue(handle.IsValid);
                Assert.AreEqual(1, _pool.InUseCount);
                ref_ = handle.Value;
            }

            Assert.AreEqual(0, _pool.InUseCount, "Dispose sonrası InUse=0 olmalı.");
            Assert.AreEqual(1, ref_.DespawnCount, "OnDespawn çağrılmış olmalı.");
        }

        [Test]
        public void GetHandle_NullValue_ImplicitBoolFalse()
        {
            var handle = new PoolHandle<FakePoolable>(); // default struct
            Assert.IsFalse((bool)handle);
        }

        [Test]
        public void GetBatchHandle_DisposeReleasesAllItems()
        {
            using (var batch = _pool.GetBatchHandle(3))
            {
                Assert.AreEqual(3, batch.Count);
                Assert.AreEqual(3, _pool.InUseCount);
            }

            Assert.AreEqual(0, _pool.InUseCount, "Batch dispose sonrası tüm objeler iade edilmeli.");
        }

        [Test]
        public void GetBatchHandle_WithSparseNulls_DisposesRemainingItems()
        {
            var item1 = _pool.Get();
            var item2 = _pool.Get();

            var arr = new FakePoolable[] { null, item1, null, item2 };
            var batch = new PoolBatchHandle<FakePoolable>(arr, 2, _pool);

            Assert.AreEqual(2, _pool.InUseCount);
            batch.Dispose();
            Assert.AreEqual(0, _pool.InUseCount, "Sparse null dizideki tüm geçerli objeler iade edilmeli.");

            // Idempotent dispose check
            batch.Dispose();
            Assert.AreEqual(0, _pool.InUseCount);
        }

        [Test]
        public void ResourceProfiler_AutoHooksPoolDiagnostics_RecordsSpawnsAndReleases()
        {
            using var profiler = new ResourceProfiler(autoHookPoolDiagnostics: true);

            var item = _pool.Get();
            _pool.Release(item);

            profiler.Tick();
            var record = profiler.LastFrame;

            Assert.AreEqual(1, record.SpawnsThisFrame);
            Assert.AreEqual(1, record.ReleasesThisFrame);
        }

        // ─────────────────────────────────────────────────────────────
        //  RELEASE ALL
        // ─────────────────────────────────────────────────────────────

        [Test]
        public void ReleaseAll_ReleasesEveryInUseObject()
        {
            _pool.Get(); _pool.Get(); _pool.Get();
            Assert.AreEqual(3, _pool.InUseCount);

            _pool.ReleaseAll();

            Assert.AreEqual(0, _pool.InUseCount);
        }

        // ─────────────────────────────────────────────────────────────
        //  TRIM
        // ─────────────────────────────────────────────────────────────

        [Test]
        public void TrimTo_ReducesAvailablePool()
        {
            _pool.WarmUp(8);
            Assert.GreaterOrEqual(_pool.AvailableCount, 8);

            _pool.TrimTo(3);
            Assert.LessOrEqual(_pool.AvailableCount, 3);
        }

        [Test]
        public void TrimTo_RespectsMinRetainSize()
        {
            _pool.WarmUp(5);
            _pool.TrimTo(0); // minRetainSize = 2 default'ta

            Assert.GreaterOrEqual(_pool.AvailableCount, 2);
        }

        // ─────────────────────────────────────────────────────────────
        //  STATS & DIAGNOSTICS
        // ─────────────────────────────────────────────────────────────

        [Test]
        public void GetStats_ReflectsCurrentState()
        {
            _pool.Get(); _pool.Get();
            var stats = _pool.GetStats();

            Assert.AreEqual("TestPool", stats.PoolId);
            Assert.AreEqual(2, stats.InUse);
            Assert.AreEqual(2, stats.TotalSpawned);
        }

        // ─────────────────────────────────────────────────────────────
        //  DISPOSE
        // ─────────────────────────────────────────────────────────────

        [Test]
        public void Dispose_PreventsSubsequentGet()
        {
            _pool.Dispose();
            Assert.Throws<ObjectDisposedException>(() => _pool.Get());
        }

        [Test]
        public void Dispose_CanBeCalledMultipleTimes()
        {
            _pool.Dispose();
            Assert.DoesNotThrow(() => _pool.Dispose());
        }

        // ─────────────────────────────────────────────────────────────
        //  INVALID OBJECT CULLING
        // ─────────────────────────────────────────────────────────────

        [Test]
        public void Get_CullsInvalidObjectsFromQueue()
        {
            // Manuel olarak invalid obje oluşturup pool'a zorla koy
            var obj = _pool.Get();
            obj.IsValid = false;
            _pool.Release(obj);

            // Sonraki Get() bunu atlamalı, yeni obje oluşturmalı
            var next = _pool.Get();
            Assert.IsNotNull(next);
            Assert.IsTrue(next.IsValid);
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  POOL REGISTRY TESTS
    // ─────────────────────────────────────────────────────────────────

    [TestFixture]
    [Category("ResourceSystem")]
    public sealed class PoolRegistryTests
    {
        private GameObject _prefabGO;
        private FakePoolable _prefab;
        private PoolRegistry _registry;

        [SetUp]
        public void SetUp()
        {
            _prefabGO = new GameObject("RegTestPrefab");
            _prefab = _prefabGO.AddComponent<FakePoolable>();
            _registry = new PoolRegistry();
        }

        [TearDown]
        public void TearDown()
        {
            _registry.Dispose();
            if (_prefabGO) UnityEngine.Object.DestroyImmediate(_prefabGO);
        }

        [Test]
        public void Register_ThenGetPool_ReturnsSamePool()
        {
            _registry.Register(_prefab);
            var pool = _registry.GetPool<FakePoolable>();
            Assert.IsNotNull(pool);
        }

        [Test]
        public void Register_Duplicate_ThrowsInvalidOperation()
        {
            _registry.Register(_prefab);
            Assert.Throws<InvalidOperationException>(() => _registry.Register(_prefab));
        }

        [Test]
        public void GetPool_Unregistered_ThrowsKeyNotFound()
        {
            Assert.Throws<System.Collections.Generic.KeyNotFoundException>(
                () => _registry.GetPool<FakePoolable>());
        }

        [Test]
        public void Unregister_RemovesPool()
        {
            _registry.Register(_prefab);
            bool removed = _registry.Unregister<FakePoolable>();

            Assert.IsTrue(removed);
            Assert.IsFalse(_registry.IsRegistered<FakePoolable>());
        }

        [Test]
        public void Get_ConvenienceMethod_Works()
        {
            _registry.Register(_prefab, new PoolConfig
            {
                initialSize = 2,
                maxSize = 5,
                createIfEmpty = true,
                syncFallbackOnGet = true,
                expandStep = 1,
                preloadBatchPerFrame = 2
            });

            var obj = _registry.Get<FakePoolable>();
            Assert.IsNotNull(obj);
        }

        [Test]
        public void IsRegistered_ReturnsCorrectValue()
        {
            Assert.IsFalse(_registry.IsRegistered<FakePoolable>());
            _registry.Register(_prefab);
            Assert.IsTrue(_registry.IsRegistered<FakePoolable>());
        }

        [UnityTest]
        public IEnumerator PreloadAllAsync_ViaIPool_PreloadsAllRegisteredPools()
        {
            _registry.Register(_prefab, new PoolConfig
            {
                initialSize = 3,
                maxSize = 10,
                createIfEmpty = true,
                syncFallbackOnGet = true
            }, poolId: "TestPreloadPool");

            bool completed = false;
            _ = RunPreload();
            async Task RunPreload()
            {
                await _registry.PreloadAllAsync();
                completed = true;
            }

            yield return new WaitUntil(() => completed);

            var pool = _registry.GetPool<FakePoolable>();
            Assert.AreEqual(3, pool.AvailableCount);
            Assert.IsTrue(pool.PreloadComplete);
        }

        [Test]
        public void TryGetPoolById_ReturnsIPool_AllowsTrimAndReleaseAll()
        {
            var pool = _registry.Register(_prefab, new PoolConfig
            {
                initialSize = 2,
                maxSize = 5,
                createIfEmpty = true,
                syncFallbackOnGet = true,
                minRetainSize = 0
            }, poolId: "Pool_DirectAction");

            var obj = pool.Get();
            Assert.AreEqual(1, pool.InUseCount);

            bool found = _registry.TryGetPoolById("Pool_DirectAction", out IPool ipool);
            Assert.IsTrue(found);
            Assert.AreEqual(typeof(FakePoolable), ipool.ElementType);

            ipool.ReleaseAll();
            Assert.AreEqual(0, pool.InUseCount);
            Assert.GreaterOrEqual(pool.AvailableCount, 1);

            ipool.TrimTo(0);
            Assert.AreEqual(0, pool.AvailableCount);
        }

        [Test]
        public void PoolDiagnostics_GetAllStats_ReadsPoolStatsSafely()
        {
            _registry.Register(_prefab, new PoolConfig
            {
                initialSize = 2,
                maxSize = 5,
                createIfEmpty = true,
                syncFallbackOnGet = true
            }, poolId: "DiagPool_Test");

            var stats = PoolDiagnostics.GetAllStats();
            Assert.IsNotNull(stats);
            Assert.IsTrue(stats.Exists(s => s.PoolId == "DiagPool_Test"));
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  WARMUP STRATEGY TESTS
    // ─────────────────────────────────────────────────────────────────

    [TestFixture]
    [Category("ResourceSystem")]
    public sealed class WarmupStrategyTests
    {
        private int _warmedCount;
        private int _failedCount;

        [SetUp]
        public void SetUp()
        {
            _warmedCount = 0;
            _failedCount = 0;
        }

        [UnityTest]
        public IEnumerator Execute_Sequential_CallsAllEntries()
        {
            var strategy = new PoolWarmupStrategy(WarmupMode.Sequential);
            int callCount = 0;

            for (int i = 0; i < 5; i++)
            {
                var entry = new WarmupEntry
                {
                    PoolId = $"Pool_{i}",
                    Priority = i * 10,
                    WarmupTask = async () => { await Task.Yield(); callCount++; },
                };
                strategy.Add(entry);
            }

            strategy.OnPoolWarmedUp += _ => _warmedCount++;
            strategy.OnPoolFailed += _ => _failedCount++;

            bool done = false;
            _ = RunAsync();
            async Task RunAsync() { await strategy.ExecuteAsync(); done = true; }

            yield return new WaitUntil(() => done);

            Assert.AreEqual(5, callCount);
            Assert.AreEqual(5, _warmedCount);
            Assert.AreEqual(0, _failedCount);
        }

        [UnityTest]
        public IEnumerator Execute_WithFailingEntry_NotifiesOnPoolFailed()
        {
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex(".*Intentional test failure.*"));

            var strategy = new PoolWarmupStrategy(WarmupMode.Sequential);
            strategy.Add(new WarmupEntry
            {
                PoolId = "FailPool",
                Priority = 0,
                WarmupTask = () => throw new Exception("Intentional test failure"),
            });

            strategy.OnPoolFailed += _ => _failedCount++;

            bool done = false;
            _ = RunAsync();
            async Task RunAsync()
            {
                try { await strategy.ExecuteAsync(); } catch { }
                done = true;
            }

            yield return new WaitUntil(() => done);
            Assert.AreEqual(1, _failedCount);
        }

        [UnityTest]
        public IEnumerator Execute_Parallel_RunsOnMainThreadWithoutExceptions()
        {
            var strategy = new PoolWarmupStrategy(WarmupMode.Parallel);
            int mainThreadAccessCount = 0;

            for (int i = 0; i < 4; i++)
            {
                int id = i;
                strategy.Add(new WarmupEntry
                {
                    PoolId = $"ParallelPool_{id}",
                    Priority = 10,
                    WarmupTask = () =>
                    {
                        // Unity main thread API call
                        var go = new GameObject($"TempTestGO_{id}");
                        mainThreadAccessCount++;
                        UnityEngine.Object.DestroyImmediate(go);
                        return Task.CompletedTask;
                    }
                });
            }

            strategy.OnPoolWarmedUp += _ => _warmedCount++;

            bool done = false;
            _ = RunAsync();
            async Task RunAsync() { await strategy.ExecuteAsync(); done = true; }

            yield return new WaitUntil(() => done);

            Assert.AreEqual(4, mainThreadAccessCount);
            Assert.AreEqual(4, _warmedCount);
            Assert.AreEqual(0, _failedCount);
        }

        [UnityTest]
        public IEnumerator Execute_Batched_RunsOnMainThreadWithoutExceptions()
        {
            var strategy = new PoolWarmupStrategy(WarmupMode.Batched, batchSize: 2);
            int callCount = 0;

            for (int i = 0; i < 4; i++)
            {
                int id = i;
                strategy.Add(new WarmupEntry
                {
                    PoolId = $"BatchedPool_{id}",
                    Priority = 10,
                    WarmupTask = () =>
                    {
                        var go = new GameObject($"TempBatchedGO_{id}");
                        callCount++;
                        UnityEngine.Object.DestroyImmediate(go);
                        return Task.CompletedTask;
                    }
                });
            }

            strategy.OnPoolWarmedUp += _ => _warmedCount++;

            bool done = false;
            _ = RunAsync();
            async Task RunAsync() { await strategy.ExecuteAsync(); done = true; }

            yield return new WaitUntil(() => done);

            Assert.AreEqual(4, callCount);
            Assert.AreEqual(4, _warmedCount);
        }

        [UnityTest]
        public IEnumerator Execute_PriorityOrdered_RunsOnMainThreadWithoutExceptions()
        {
            var strategy = new PoolWarmupStrategy(WarmupMode.PriorityOrdered);
            int callCount = 0;

            for (int i = 0; i < 4; i++)
            {
                int id = i;
                strategy.Add(new WarmupEntry
                {
                    PoolId = $"PriorityPool_{id}",
                    Priority = id * 10,
                    Critical = id == 0,
                    WarmupTask = () =>
                    {
                        var go = new GameObject($"TempPriorityGO_{id}");
                        callCount++;
                        UnityEngine.Object.DestroyImmediate(go);
                        return Task.CompletedTask;
                    }
                });
            }

            strategy.OnPoolWarmedUp += _ => _warmedCount++;

            bool done = false;
            _ = RunAsync();
            async Task RunAsync() { await strategy.ExecuteAsync(); done = true; }

            yield return new WaitUntil(() => done);

            Assert.AreEqual(4, callCount);
            Assert.AreEqual(4, _warmedCount);
        }
    }
}
