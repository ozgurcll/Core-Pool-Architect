# ResourceSystem — Tam Dokümantasyon
### Generic Object Pool & Resource Manager · Unity C# · Addressables

---

> **Bu doküman kime göre yazıldı?**
> Unity bilen, C# bilen ama bu sistemi ilk defa kuracak olan birine.
> "Bu ne işe yarıyor, neden böyle yapıldı, ben nasıl kullanacağım" sorularına cevap verir.
> Kod yorumlarını tekrar etmez, mimari tasarım kararlarını ve **neden** sorusunu cevaplar.

---

## İçindekiler

1. [Sistem Neden Var?](#1-sistem-neden-var)
2. [Mimari Haritası](#2-mimari-haritası)
3. [Core Katmanı](#3-core-katmanı)
   - IPoolable
   - IPool (Non-Generic Arayüz)
   - PoolConfig & PoolConfigSO
   - PoolHandle & PoolBatchHandle
   - GenericObjectPool
   - PoolRegistry
   - PoolWarmupStrategy
4. [Memory Katmanı](#4-memory-katmanı)
   - MemoryBudget & MemoryTier
   - MemoryMonitor
   - MemoryPressureHandler
   - UnloadScheduler
   - MonotonicTime (64-Bit Monotonic Zamanlayıcı)
5. [Addressables Katmanı](#5-addressables-katmanı)
   - AssetEntry & AssetHandle
   - AddressablesLoader
   - AssetManifestSO (groupTag & concurrentLoadOverride)
   - AddressablesPreloader
   - AssetHandleTracker
6. [Diagnostics Katmanı](#6-diagnostics-katmanı)
   - PoolDiagnostics
   - ResourceProfiler
   - MemorySnapshot & MemorySnapshotDiff
7. [Bootstrap Katmanı](#7-bootstrap-katmanı)
   - ResourceSystemBootstrap (Senkron Core & WhenReadyAsync)
   - SceneResourceLoader
8. [Editor Araçları](#8-editor-araçları)
   - Pool Monitor (PoolEditorWindow)
   - Resource Manager (ResourceManagerWindow)
   - PoolConfigDrawer & AssetManifestSOInspector
   - Assembly İzolasyonu (ResourceSystem.Editor.asmdef)
9. [Test Suite (73 EditMode Testi)](#9-test-suite)
10. [Kurulum Rehberi](#10-kurulum-rehberi)
11. [Sık Kullanım Örnekleri](#11-sık-kullanım-örnekleri)
12. [Sık Yapılan Hatalar](#12-sık-yapılan-hatalar)
13. [Performans Notları](#13-performans-notları)

---

## 1. Sistem Neden Var?

### Problem 1: Instantiate/Destroy döngüsü GC patlatır

Unity'de bir mermi ateşlendiğinde veya düşman spawn edildiğinde çoğu proje şunu yapar:

```csharp
// YANLIŞ — her ateşte yeni obje yaratır
var bullet = Instantiate(bulletPrefab);
// ...
Destroy(bullet); // GC baskısı oluşturur
```

Bunu saniyede 60 kez yaparsanız, Garbage Collector birikiyor ve bir noktada **frame spike** atar. Yani oyun 1-2 frame donuyor. Competitive veya akıcı oyunlarda bu ölüm demektir.

**Çözüm: Object Pool.** Objeyi baştan yarat, kullan, geri koy, tekrar kullan.

```
[Havuz] → Get() → [Oyun kodu kullanıyor] → Release() → [Havuz]
```

GC baskısı: sıfır. Spike: yok.

---

### Problem 2: Sahne geçişlerinde asset yönetimi kaos

Büyük bir harita açıyorsunuz. Haritanın texture'ları, ses dosyaları, prefab'ları var. Bunları:
- Ne zaman yükleyeceksiniz?
- Yükleme sırasında kullanıcıya ne göstereceksiniz?
- Bellek dolunca neyi atacaksınız?
- Kritik bir asset yüklenemezse ne yapacaksınız?

Bu soruları cevapsız bırakan projeler büyüdükçe çöker. Bu sistem, Addressables altyapısını kullanarak **sahne manifest'leri (`AssetManifestSO`)** üzerinden yükleme sırasını (öncelik, paralel indirme, grup filtreleme) otomatik yönetir.

---

### Problem 3: Mobil cihazlarda bellek limiti

iPhone 12'nin kullanılabilir RAM'i yaklaşık 2.5 GB'tır. Android tarafında 2 GB'lık cihazlar hâlâ piyasada yaygındır. Oyununuz fazla bellek kullanırsa mobil işletim sistemleri oyunu **sessizce öldürür** (Out Of Memory - OOM Crash, crash log bile bırakmaz).

Bu sistem belleği arka planda sürekli izler (`MemoryMonitor`), baskı arttığında **öncelik sırasına göre** asset'leri otomatik temizler (`MemoryPressureHandler`).

---

## 2. Mimari Haritası

Sistem 6 bağımsız katmandan oluşur. Her katman bir şeyi iyi yapar, başkasının işine karışmaz.

```
┌─────────────────────────────────────────────────────────────┐
│                    OYUN KODUNUZ                              │
│   BulletShooter · EnemySpawner · InventoryUI · vb.          │
└────────────────────┬────────────────────────────────────────┘
                     │ kullanır
┌────────────────────▼────────────────────────────────────────┐
│                  BOOTSTRAP                                   │
│   ResourceSystemBootstrap · SceneResourceLoader             │
│   (Awake'te senkron core başlatma, manifest preload)         │
└──────┬──────────────┬──────────────────────────┬────────────┘
       │              │                          │
┌──────▼──────┐ ┌─────▼──────────┐ ┌────────────▼────────────┐
│    CORE     │ │    MEMORY      │ │      ADDRESSABLES        │
│             │ │                │ │                          │
│ IPoolable   │ │ MemoryBudget   │ │ AssetEntry               │
│ IPool       │ │ MemoryMonitor  │ │ AddressablesLoader       │
│ PoolConfig  │ │ PressureHandler│ │ AssetManifestSO          │
│ PoolHandle  │ │ UnloadScheduler│ │ AddressablesPreloader    │
│ GenericPool │ │ MonotonicTime  │ │ AssetHandleTracker       │
│ PoolRegistry│ │                │ │                          │
│ WarmupStrat.│ │                │ │                          │
└──────┬──────┘ └─────┬──────────┘ └────────────┬────────────┘
       │              │                          │
┌──────▼──────────────▼──────────────────────────▼────────────┐
│                   DIAGNOSTICS                                │
│   PoolDiagnostics · ResourceProfiler · MemorySnapshot       │
│   (Global sayaçlar, lock-free bildirim, Profiler)          │
└─────────────────────────────────────────────────────────────┘
```

**Bağımlılık yönü:** Üst katmanlar alt katmanları kullanır, alt katmanlar üst katmanları bilmez. Core katmanı Addressables bilmez. Editör kodları ise runtime assembly'den tamamen ayrı bir `ResourceSystem.Editor.asmdef` altında çalışır.

---

## 3. Core Katmanı

Pool sisteminin çekirdeğidir. Dış paketlere veya Addressables'a bağımlı değildir.

---

### `IPoolable` — Havuza Girebilmenin Bilet Fiyatı

**Dosya:** `Assets/Scripts/IPoolable.cs`

Pool'dan alınıp geri verilebilmek için her bileşenin bu interface'i uygulaması gerekir:

```csharp
public interface IPoolable
{
    void OnSpawn();     // Havuzdan çıkarılınca — "hayata dön"
    void OnDespawn();   // Havuza iadede — "uyu"
    bool IsValid { get; } // Hâlâ sağlıklı mı?
}
```

**Neden `IsValid` var?**

Bir objeyi havuza iade ettiniz. Sonra başka bir kod hatayla o objeyi haricen `Destroy` etti. Bir sonraki `Get()` çağrısında havuz bu null/bozuk objeyi size vermek zorunda kalırdı. `IsValid` bunu önler — pool her çıkarımda kontrol eder, bozuksa çöpe atar (`culled`).

**Uygulama örneği:**

```csharp
public class Bullet : MonoBehaviour, IPoolable
{
    private Rigidbody _rb;
    private float _timer;

    // IsValid: GameObject yok edilmediyse geçerli
    public bool IsValid => this != null && gameObject != null;

    public void OnSpawn()
    {
        _timer = 5f;
        _rb = GetComponent<Rigidbody>();
        _rb.velocity = transform.forward * 20f;
    }

    public void OnDespawn()
    {
        _rb.velocity = Vector3.zero;
        // Event unsub, coroutine durdur, state sıfırla
    }
}
```

> **Önemli Not:** `GenericObjectPool<T>` doğrudan Unity GameObject ve Component yaşam döngüsüyle çalıştığı için `where T : Component, IPoolable` kısıtına sahiptir. `OnDespawn` içinde asla `Destroy(gameObject)` çağırmayın!

---

**Genişletilmiş Context Interface'i:**

```csharp
// Spawn anında ek veri iletmek istiyorsanız:
public interface IPoolableWithContext<TContext> : IPoolable
{
    void OnSpawn(TContext context);
}

// Örnek: Bullet spawn sırasında hasar değeri vermek
public class Bullet : MonoBehaviour, IPoolableWithContext<BulletContext>
{
    public struct BulletContext { public int Damage; public Vector3 Direction; }

    public bool IsValid => this != null && gameObject != null;
    public void OnSpawn() { /* varsayılan spawn */ }

    public void OnSpawn(BulletContext ctx)
    {
        _damage = ctx.Damage;
        _rb.velocity = ctx.Direction * 20f;
    }

    public void OnDespawn() { }
}

// Kullanım:
var bullet = pool.Get(new BulletContext { Damage = 50, Direction = fireDir });
```

---

### `IPool` — Tip-Agnostik Havuz Arayüzü

**Dosya:** `Assets/Scripts/IPool.cs`

Havuzların generic tip parametresinden (`<T>`) bağımsız olarak toplu yönetilmesini (Preload, Trim, Release, Clear) ve istatistiklerinin sorgulanmasını sağlayan non-generic arayüzdür:

```csharp
public interface IPool : IDisposable
{
    string PoolId { get; }
    Type ElementType { get; }
    int AvailableCount { get; }
    int InUseCount { get; }
    int TotalCount { get; }
    bool PreloadComplete { get; }
    bool IsDisposed { get; }

    PoolStats GetStats();
    Task PreloadAsync(IProgress<float> progress = null, CancellationToken ct = default);
    void ReleaseAll();
    int TrimTo(int targetSize);
    int TrimIdle();
    void Clear();
}
```

**Neden `IPool` var? (Reflection Katili)**

Önceki sistemlerde `PoolRegistry` havuzları `Dictionary<Type, object>` olarak tutuyordu. `PreloadAllAsync()` veya `TrimAll()` çağrıldığında havuzun tipini bilemediği için `pool.GetType().GetMethod("TrimTo").Invoke(...)` şeklinde **reflection** kullanıyordu. 
Bu durum:
1. Her çağrıda Garbage Collector tahsisi (boxing) yapıyordu.
2. Reflection araması CPU maliyetliydi.
3. Derleme zamanı tip kontrolü yoktu.

`IPool` arayüzü sayesinde `GenericObjectPool<T>` doğrudan `IPool` implemente eder. `PoolRegistry`, `PoolDiagnostics` ve Editor pencereleri reflection kullanmadan, doğrudan arayüz metotlarını sıfır maliyetle çağırır.

---

### `PoolConfig` & `PoolConfigSO` — Havuzun Davranışını Belirler

**Dosya:** `Assets/Scripts/PoolConfig.cs`

İki formu vardır: Inspector'dan düzenlenebilen **ScriptableObject (`PoolConfigSO`)** ve kod içinde hızlıca kullanılabilen **struct (`PoolConfig`)**.

**ScriptableObject versiyonu:**

```
Create > ResourceSystem > Pool Config
```

**Struct versiyonu (hızlı prototipleme):**

```csharp
var config = PoolConfig.Default;
config.initialSize = 50;
config.maxSize = 200;
config.profilerMarkers = true;
```

**Ayarların anlamı:**

| Ayar | Tip | Varsayılan | Ne Yapar | Ne Zaman Değiştirirsiniz |
|---|---|---|---|---|
| `initialSize` | int | 10 | Sahne yüklenirken önceden yaratılan obje sayısı | Ne kadar büyükse ilk frame o kadar akıcı olur ama yükleme ekranı uzar |
| `maxSize` | int | 100 | Havuzun tutabileceği maksimum obje (0 = sınırsız) | Sınırsız bırakırsanız bellek patlayabilir; her zaman limit koyun |
| `autoExpand` | bool | true | Havuz dolunca otomatik büyüsün mü? | Genellikle true. False yaparsanız Get() boşken null döner |
| `expandStep` | int | 5 | Büyürken tek seferde kaç obje üretilsin | 1 = tembel büyüme, 5 = dengeli, 10 = agresif büyüme |
| `createIfEmpty` | bool | true | Havuz boşken anlık Get() için obje üretilsin mi? | True ise havuz boş kalsa bile anında üretip verir |
| `syncFallbackOnGet` | bool | true | Preload bitmediyse senkron Instantiate yapılsın mı? | Preload henüz bitmeden mermi sıkılırsa takılmadan verir |
| `preloadBatchPerFrame` | int | 5 | Asenkron preload'da her frame üretilecek obje sayısı | Düşük değer frame spike'ı önler, yüksek değer süreyi kısaltır |
| `idleTimeoutSeconds` | float | 60f | Bu süre boyunca bekleyen objeler trim adayı olur | Uzun süre kullanılmayan objeleri atarak RAM temizler |
| `minRetainSize` | int | 5 | TrimTo'nun inmeyeceği minimum taban sayısı | Warm-up maliyetini sıfırlamamak için havuzda kalacak garanti sayı |
| `verboseLogging` | bool | false | Havuz olaylarını konsola ayrıntılı yazdırır | Debug aşamasında açılır, release'de kapatılır |
| `profilerMarkers` | bool | true | Unity Profiler'a Spawn ve Release sayaçlarını kaydeder | Profiler analizi için true tutulmalıdır |

---

### `PoolHandle<T>` & `PoolBatchHandle<T>` — Otomatik İade Mekanizması

**Dosya:** `Assets/Scripts/PoolHandle.cs`

Object pool'un en büyük tehlikesi şudur: objeyi alırsınız, kullanırsınız, ama iade etmeyi unutursunuz. Zaman içinde havuz kurur, oyun null döndürmeye başlar veya kontrolsüz genişler.

`PoolHandle<T>` bunu C#'ın `using` mekanizması ile çözer:

```csharp
// "using" bloğu bittiğinde Dispose() otomatik çağrılır
// Dispose() → pool.Release(handle.Value) demek
using var handle = pool.GetHandle();

if (!handle) return; // null kontrolü — implicit bool cast

handle.Value.transform.position = spawnPoint;
// Blok bitince otomatik iade — unutma riski sıfır!
```

**Ne zaman handle, ne zaman doğrudan Get()?**

```csharp
// Handle kullanın — kısa süreli, belirli bir fonksiyon veya kapsam içindeyse:
using var fx = pool.GetHandle();

// Doğrudan Get() kullanın — objenin ne zaman biteceği belli değilse:
// (ör: düşman öldüğünde veya mermi duvara çarptığında iade edilecekse)
var enemy = pool.Get();
// ... düşman sınıfı ölünce pool.Release(this) çağırır
```

#### `PoolBatchHandle<T>` — Çoklu Obje İadesi

Aynı anda birden fazla objeyi havuzdan alıp tek using bloğunda güvenle yönetir:

```csharp
// 10 mermiyi aynı anda havuzdan al
using var batch = pool.GetBatchHandle(10);

for (int i = 0; i < batch.Count; i++)
{
    batch[i].Fire();
}
// Blok bitince 10'u da otomatik havuza iade edilir
```

> **Sızıntı Önleme & Idempotency:** `PoolBatchHandle.Dispose()` döngüsü `Count` yerine tüm dizi (`Values.Length`) üzerinde döner. İade edilen her eleman `Values[i] = null` yapılır. Böylece aradaki null slotlar atlanmaz ve `Dispose()` birden fazla kez çağrılsa bile aynı obje iki kez release edilmez.

---

### `GenericObjectPool<T>` — Sistemin Kalbi

**Dosya:** `Assets/Scripts/GenericObjectPool.cs`

Bu sınıf tüm pool mantığını barındırır.

#### 1. Oluşturma
```csharp
var pool = new GenericObjectPool<Bullet>(
    prefab: bulletPrefab,
    parent: transform,           // Havuzdaki kullanılmayan objelerin duracağı Transform
    config: PoolConfig.Default,
    poolId: "BulletPool"         // Diagnostics için benzersiz ID
);
```

`parent` neden önemli? Kullanılmayan objeler bu transform altında pasif (`SetActive(false)`) olarak saklanır. Sahne hierarchy'sini temiz tutar.

#### 2. Preload — Önceden Doldurma (Main-Thread Asenkron)
```csharp
private async void Awake()
{
    var progress = new Progress<float>(p => loadingBar.fillAmount = p);
    await pool.PreloadAsync(progress);
    // Artık 'initialSize' kadar obje hazır, ilk Get() anında return eder
}
```

* **Neden asenkron?** 100 obje yaratmak 100 `Instantiate` demektir. Tek frame'de çağrılırsa oyun donar. `PreloadAsync`, `preloadBatchPerFrame` kadar yaratıp aralarda `await Task.Yield()` ile frame atlar.
* **Concurrency Guard:** Eşzamanlı iki `PreloadAsync` çağrısının çakışmaması için `SemaphoreSlim` kilidi kullanılır.

#### 3. Get() — Havuzdan Obje Al
```csharp
var bullet = pool.Get();

if (bullet == null)
{
    Debug.LogWarning("Havuz tükendi veya limit aşıldı!");
    return;
}

bullet.transform.SetPositionAndRotation(firePos, fireRot);
```

* **Taşma Düzeltmesi (maxSize Guard):** `autoExpand=true` iken havuz dolduğunda `ExpandPool()` havuzu doldurur ve ardından obje doğrudan kuyruktan (`_available.Dequeue()`) alınır. Fazladan fazlalık obje üretilerek `maxSize` sınırının aşılması kesin olarak engellenir.
* **SafeDestroy:** Test ortamında (EditMode) veya oyunda (PlayMode) objeler yok edilirken ortama göre `DestroyImmediate` veya `Destroy` seçilir.

#### 4. Release() — Havuza İade Et
```csharp
// Tekli iade
pool.Release(bullet);

// Tüm kullanımdaki objeleri tek seferde iade et (Level reset / sahne sonu)
pool.ReleaseAll();
```

#### 5. Trim & Clear — Bellek Tasarrufu
```csharp
// Havuzdaki boş objeleri 10 adede düşür (minRetainSize altına inmez)
pool.TrimTo(10);

// Zaman aşımına uğrayan objeleri temizle (30-60 saniyede bir çağrılır)
pool.TrimIdle();

// Havuzdaki tüm boşta bekleyen objeleri anında temizle
pool.Clear();
```

#### 6. Events — Havuz Hareketlerini Dinleyin
```csharp
pool.OnSpawned         += obj => Debug.Log($"Spawn: {obj.name}");
pool.OnReleased        += obj => Debug.Log($"Release: {obj.name}");
pool.OnPreloadComplete += ()  => Debug.Log("Preload tamamlandı!");
pool.OnCapacityChanged += (avail, inUse) => UpdateBar(avail, inUse);
pool.OnStatsUpdated    += stats => Debug.Log($"Fill: {stats.FillRatio:P0}");
```

---

### `PoolRegistry` — Çoklu Havuz Yönetimi (Sıfır Reflection)

**Dosya:** `Assets/Scripts/PoolRegistry.cs`

Onlarca farklı havuz tipini tek çatı altında toplar:

```csharp
var registry = new PoolRegistry(parentTransform);

// Kayıt
registry.Register(goblinPrefab, new PoolConfig { initialSize = 20 });
registry.Register(trollPrefab,  new PoolConfig { initialSize = 5 });
registry.Register(dragonPrefab, new PoolConfig { initialSize = 1 });

// Sıfır Reflection ile Tümünü Preload Et
await registry.PreloadAllAsync(progress);

// Tip-Güvenli Obje Al/Ver
var goblin = registry.Get<GoblinEnemy>();
registry.Release(goblin);

// ID ile Tip-Agnostik IPool Erişimi
if (registry.TryGetPoolById("Pool<GoblinEnemy>", out IPool pool))
{
    pool.TrimTo(0);
}

// Toplu Temizlik
registry.ReleaseAll();
registry.TrimAll(targetSize: 0);
registry.TrimIdleAll();
```

---

### `PoolWarmupStrategy` — Ana İş Parçacığı Uyumlu Isınma Sıralaması

**Dosya:** `Assets/Scripts/PoolWarmupStrategy.cs`

Bir sahne yüklenirken onlarca havuzun aynı anda doldurulması CPU spike'ına neden olur. `PoolWarmupStrategy` havuzların yüklenme önceliğini belirler.

**5 Farklı Mod:**
```
Parallel            — Hepsini eşzamanlı yükler.
Sequential          — Birer birer yükler.
PriorityOrdered     — Critical olanlar önce sıralı, diğerleri paralel. (ÖNERİLEN)
Batched             — Belirli gruplar halinde, gruplar arası frame atlayarak.
LoadingScreenSynced — Yükleme çubuğu ilerlemesine göre senkronize.
```

> **Unity API Thread-Safety:** Unity'de `Instantiate()` ve `GameObject` işlemleri arka plan thread'lerinde çağrılamaz (`UnityException`). Bu nedenle tüm modlar `Task.WhenAll` ve `await Task.Yield()` kullanarak **Unity ana iş parçacığı (main thread)** üzerinde güvenle çalışır. Arka plan `Task.Run` kullanımı tamamen kaldırılmıştır.

---

## 4. Memory Katmanı

Cihaz belleğini izleyen ve baskı anında asset'leri serbest bırakan katmandır.

---

### `MemoryBudget` & `MemoryTier` — Platform Bazlı Bütçe

**Dosya:** `Assets/Scripts/MemoryBudget.cs`

```
Create > ResourceSystem > Memory Budget
```

**Tier Sistemi:**
* `MemoryTier.Low` (< 2 GB RAM cihazlar) → 128 MB bütçe
* `MemoryTier.Medium` (3-4 GB RAM) → 256 MB bütçe
* `MemoryTier.High` (4+ GB RAM / PC) → 512 MB bütçe
* `MemoryTier.Custom` → `customBudgetMB` kullanılır
* `MemoryTier.Auto = 4` (Varsayılan) → `DetectAndApplyTier()` ile donanım RAM'ine (`SystemInfo.systemMemorySize`) bakarak otomatik tier atar (`overrideTier = detected`).

**Baskı Eşikleri:**
* `warningRatio = 0.70` (%70 doluluk) → Preload asset'leri boşaltılır.
* `criticalRatio = 0.85` (%85 doluluk) → Low ve Normal asset'ler boşaltılır, havuzlar trim edilir.
* `emergencyRatio = 0.95` (%95 doluluk) → Kullanılmayan her şey atılır, GC.Collect zorlanır.

---

### `MemoryMonitor` — Kesintisiz Bellek İzleme

**Dosya:** `Assets/Scripts/MemoryMonitor.cs`

Arka planda çalışarak belleği düzenli aralıklarla ölçer (`TakeSample()`):

```csharp
var monitor = new MemoryMonitor(
    budget: memoryBudgetSO,
    assetBytesProvider: () => tracker.TotalEstimatedBytes
);

monitor.OnPressureChanged += (level, sample) =>
{
    Debug.LogWarning($"Baskı Seviyesi: {level} ({sample.BudgetRatio:P0})");
};

monitor.Start();
```

#### Cooldown & Acil Durum Geçiş Koruması
* **Acil Durum Baypası:** Bellek Warning (%70) seviyesinden aniden Emergency (%95) veya Critical (%85) seviyesine sıçrarsa, 5 saniyelik flood cooldown engeline takılmaz; anında tepki verilir.
* **Negatif Sonsuz Başlangıç:** `_lastPressureTime = float.NegativeInfinity` olarak başlatılır. Böylece oyunun ilk dakikalarında bellek baskısı yükseldiğinde ilk tepki engellenmez.

---

### `MonotonicTime` — 64-Bit Monotonic Zamanlayıcı

**Dosya:** `Assets/Scripts/AssetEntry.cs`

Unity .NET Standard 2.1 ortamında 32-bit `Environment.TickCount`, bilgisayar veya telefon ~24.9 gün açık kaldığında taşarak negatif sayılara döner (`int overflow wrap-around`). Bu durum LRU yaş hesaplarını negatif yapar ve yanlış asset'lerin silinmesine yol açar.

`MonotonicTime.NowMs`, `Stopwatch.GetTimestamp()` üzerinden 64-bit hassasiyette monotonic milisaniye üretir:
```csharp
long now = MonotonicTime.NowMs; // Asla taşmaz, zamanda geri gitmez
```

---

### `UnloadScheduler` — Neyi Önce Atarız?

**Dosya:** `Assets/Scripts/UnloadScheduler.cs`

Sıfır referanslı asset'leri 4 farklı algoritmayla temizler:
1. **`UnloadByPriority(minPriority)`:** Önceliğe göre temizler.
2. **`UnloadLRU(keepCount)`:** En az kullanılanları temizler (`MonotonicTime` ile yaş farkı hesaplanır).
3. **`UnloadToTarget(targetBytes)`:** İstenen bellek miktarı açılana kadar en büyük asset'lerden başlar.
4. **`UnloadComposite()`:** Öncelik + Yaş + Boyut puanını birleştirerek en gereksiz asset'leri atar.
5. **`UnloadKey(key)`:** Belirli bir asset anahtarını anında bellekten düşürür (`OnAssetUnloaded` tetiklenir).

---

## 5. Addressables Katmanı

Asset yükleme motoru ve referans takip sistemidir.

---

### `AssetEntry` ve `AssetHandle<T>`

**Dosya:** `Assets/Scripts/AssetEntry.cs`

* **`AssetHandle<T>`:** `PoolHandle<T>` gibi RAII yapısındadır:
```csharp
using var handle = await resourceManager.LoadAsync<Texture2D>("Textures/Hero");
if (!handle) return;
portrait.texture = handle.Asset;
// Blok bittiğinde RefCount otomatik düşer
```

**LoadPriority Seviyeleri:**
* `Critical (0)`: Asla otomatik unload edilmez (Ana karakter, UI).
* `High (1)`: Sahne bitene kadar korunur.
* `Normal (2)`: Bellek baskısında unload edilebilir.
* `Low (3)`: Erken boşaltılacak dekor/arka plan asset'leri.
* `Preload (4)`: Sadece önden yüklenen, hemen silinebilir asset'ler.

---

### `AddressablesLoader`

**Dosya:** `Assets/Scripts/AddressablesLoader.cs`

* `maxConcurrentLoads = 4`: Disk I/O darboğazını önler.
* `retryCount` ve `timeoutMs`: Ağ gecikmelerine karşı koruma sağlar.
* `RegisterFallback<T>`: Yüklenemeyen asset yerine varsayılan yedek verir.

---

### `AssetManifestSO` — Sahne Asset Listesi

**Dosya:** `Assets/Scripts/AssetManifestSO.cs`

Sahnenin ihtiyaç duyduğu tüm asset'leri listeler:
* **`groupTag`:** İsteğe bağlı grup etiketi (`"UI"`, `"Enemies"`). `GetByGroupTag("UI")` ve `GetPreloadEntries("UI")` ile filtrelenebilir.
* **`concurrentLoadOverride`:** Sahneye özel eşzamanlı yükleme limiti (0 ise genel loader limiti geçerlidir).
* **`blocking`:** Bu asset yüklenemezse ve `failFastOnCritical = true` ise sahne açılışı durdurulur.

---

### `AddressablesPreloader`

**Dosya:** `Assets/Scripts/AddressablesPreloader.cs`

Manifest dosyasını okuyarak yüklemeyi koordine eder:
* Critical asset'leri tek tek sıralı ve blocking denetimiyle yükler.
* Diğer öncelikleri `concurrentLoadOverride` sınırına göre chunk'lar halinde paralel indirir.
* `groupTag` filtresi verilirse sadece o grubun asset'lerini önden yükler.
* `UnloadManifest()` ile sahne çıkışında `unloadOnSceneExit = true` asset'lerini serbest bırakır.

---

## 6. Diagnostics Katmanı

---

### `PoolDiagnostics` — Global Havuz Kaydı

**Dosya:** `Assets/Scripts/PoolDiagnostics.cs`

* **Deadlock-Safe Kilit Yönetimi:** `GetAllStats()`, `GetTotalInUse()`, `GetOverutilized()` gibi sorgular, delege listelerini kilit içinde kopyalar ve sorgulamayı kilit dışına çıkarır. Bu sayede hiçbir delege kilit altındayken çalıştırılmaz.
* **Global Bildirim:** `OnGlobalSpawned` ve `OnGlobalReleased` event'leri yayınlar.

---

### `ResourceProfiler` — Frame Bazlı Profilleme

**Dosya:** `Assets/Scripts/ResourceProfiler.cs`

* `IDisposable` implemente eder. `PoolDiagnostics` global event'lerine otomatik bağlanarak `SpawnsThisFrame` ve `ReleasesThisFrame` sayaçlarını eksiksiz doldurur.
* Ring buffer üzerinde frame geçmişini tutar ve `ExportCSV()` ile Excel çıktısı verebilir.

---

### `MemorySnapshot` & `MemorySnapshotDiff`

**Dosya:** `Assets/Scripts/MemorySnapshot.cs`

İki an arasındaki bellek farkını hesaplar:
* **`IsLeak(thresholdBytes)`:** Bellek sızıntısı eşiği dinamik parametre alır (`DefaultLeakThresholdBytes = 10 MB`). Büyük sahne yüklemelerinde yanlış pozitif alarm vermesi engellenir.

---

## 7. Bootstrap Katmanı

---

### `ResourceSystemBootstrap` — Orkestra Şefi

**Dosya:** `Assets/Scripts/ResourceSystemBootstrap.cs`

Hierarchy'de bir GameObject'e eklenir:
1. **Senkron Core Kurulumu (`InitializeCore`):** `Awake()` aşamasında `Loader`, `Tracker`, `Preloader`, `Pools`, `Scheduler`, `Monitor`, `Pressure` ve `Profiler` nesneleri senkron ayağa kalkar. Diğer script'lerin `Start()` fonksiyonunda bu nesneler asla `null` gelmez.
2. **`WhenReadyAsync()`:** Sistem ilk manifest preload'unu tamamlayana kadar bekleme imkanı sağlar:

```csharp
public class GameManager : MonoBehaviour
{
    private async void Start()
    {
        // Sistem ilk manifest'i yükleyip hazır olana kadar bekle
        await ResourceSystemBootstrap.WhenReadyAsync();

        // Artık güvenle pool veya asset çağırabilirsiniz
        var bullet = ResourceSystemBootstrap.Instance.Pools.Get<Bullet>();
    }
}
```

---

### `SceneResourceLoader` — Sahne Geçiş Koordinatörü

**Dosya:** `Assets/Scripts/SceneResourceLoader.cs`

1. Önceki sahne manifest'ini temizler (`UnloadPreviousManifest`).
2. Havuzları trim eder (`TrimPoolsOnTransition`).
3. Yeni sahne manifest'ini preload eder.
4. `allowSceneActivation = false` ile bekletip yükleme %100 olunca sahneyi aktive eder (`WaitForPreload = true`).

---

## 8. Editor Araçları

Tüm editör araçları `Assets/Scripts/Editor/` klasöründe yer alır ve `ResourceSystem.Editor.asmdef` altında tamamen izole edilmiştir.

---

### 1. Pool Monitor (`PoolEditorWindow`)
* **Menü:** `Window > ResourceSystem > Pool Monitor`
* Tüm kayıtlı havuzları canlı doluluk çubuklarıyla listeler.
* **Bağlı Butonlar:** Tablodaki her satır için "Trim" (`pool.TrimTo(0)`) ve "Release All" (`pool.ReleaseAll()`) butonları gerçek işlevlere bağlıdır.
* **Bellek Temizliği:** Kullanılan GUI dokuları `HideFlags.DontSave` ile oluşturulur; `OnDisable` ve `OnDestroy` anlarında `DestroyImmediate` ile silinir.

### 2. Resource Manager (`ResourceManagerWindow`)
* **Menü:** `Window > ResourceSystem > Resource Manager`
* Yüklü asset tablosu, bellek bütçe grafiği, profiler ve log sekmeleri içerir.
* **Bağlı Buton:** Sıfır referanslı asset'ler için tablodaki "Unload" butonu doğrudan `Scheduler.UnloadKey(entry.Key)` metodunu çalıştırır.

### 3. Özel Inspector'lar
* **`PoolConfigDrawer.cs`:** `profilerMarkers` dahil tüm alanları görsel doluluk barıyla çizer.
* **`AssetManifestSOInspector.cs`:** Ayrı dosyada çalışır; manifest içindeki öncelik sayılarını, grup etiketlerini (`groupTag`) ve eşzamanlılık limitini (`concurrentLoadOverride`) özetler.

---

## 9. Test Suite

Proje, **73 adet EditMode birim testi** ile korunmaktadır:

```
Assembly: ResourceSystem.Tests (73/73 PASSED)
├── PoolTests (30 test)
│   ├── Preload, Warmup, Get, Release, Handle
│   ├── PoolBatchHandle (Sparse nulls & Idempotent Dispose)
│   ├── IPool & PoolRegistry (Sıfır Reflection PreloadAll/TrimAll)
│   └── PoolDiagnostics Lock-Free Sorguları
└── ResourceManagerTests (43 test)
    ├── AssetHandleTracker & Ref Counting
    ├── UnloadScheduler (LRU, Composite, UnloadKey, Monotonic Time)
    ├── MemoryBudget (Auto Tier Detection, Hardware RAM)
    ├── MemoryMonitor (Emergency Cooldown Bypass, NegativeInfinity init)
    ├── AssetManifestSO (groupTag & concurrentLoadOverride)
    └── Bootstrap (Senkron Awake Kurulumu & WhenReadyAsync)
```

Çalıştırmak için: `Window > General > Test Runner > EditMode > Run All`

---

## 10. Kurulum Rehberi

### Adım 1: Paket Bağımlılıkları
`Packages/manifest.json` dosyasına Addressables eklenmelidir:
```json
{
  "dependencies": {
    "com.unity.addressables": "1.21.0"
  }
}
```

### Adım 2: Klasör ve Assembly Yapısı
```
Assets/Scripts/
├── ResourceSystem.asmdef          (Runtime)
├── IPool.cs, GenericObjectPool.cs, PoolRegistry.cs ...
├── Editor/
│   ├── ResourceSystem.Editor.asmdef (Editor Only)
│   └── PoolEditorWindow.cs, ResourceManagerWindow.cs ...
└── Tests/
    ├── ResourceSystem.Tests.asmdef (Editor Only)
    └── PoolTests.cs, ResourceManagerTests.cs
```

### Adım 3: ScriptableObject'leri Oluşturun
1. `Assets/Configs/MemoryBudget.asset` → `Create > ResourceSystem > Memory Budget`
2. `Assets/Configs/Manifest_Level01.asset` → `Create > ResourceSystem > Asset Manifest`

### Adım 4: Bootstrap Kurulumu
1. Sahnede boş bir GameObject oluşturun ve adını `[ResourceSystem]` yapın.
2. `ResourceSystemBootstrap` component'ini ekleyin.
3. `Memory Budget` ve `Initial Manifest` referanslarını bağlayın.
4. `Don't Destroy On Load = true` yapın.

---

## 11. Sık Kullanım Örnekleri

### Örnek A: Bullet Hell (Saniyede 300+ Mermi)

```csharp
public class BulletHellShooter : MonoBehaviour
{
    [SerializeField] private Bullet prefab;
    private GenericObjectPool<Bullet> _pool;

    private async void Awake()
    {
        _pool = new GenericObjectPool<Bullet>(prefab, transform,
            new PoolConfig { initialSize = 500, maxSize = 1000, autoExpand = true });
        await _pool.PreloadAsync();
    }

    private void Update()
    {
        if (!Input.GetButton("Fire1")) return;

        var bullet = _pool.Get();
        if (bullet == null) return;

        bullet.transform.SetPositionAndRotation(transform.position, transform.rotation);
    }

    private void OnDestroy() => _pool?.Dispose();
}
```

### Örnek B: Using Bloğu ile RAII Batch Handle

```csharp
public void FireShotgun(Vector3 origin, Vector3 direction)
{
    // 8 saçma mermisini tek seferde al
    using var pellets = _bulletPool.GetBatchHandle(8);

    for (int i = 0; i < pellets.Count; i++)
    {
        Vector3 spread = direction + Random.insideUnitSphere * 0.1f;
        pellets[i].transform.position = origin;
        pellets[i].Fire(spread);
    }
    // Using bloğu sonunda tüm saçmalar havuza güvenle iade edilir
}
```

### Örnek C: UI Liste Elemanı Geri Dönüşümü (Recycling)

```csharp
public class InventoryUI : MonoBehaviour
{
    [SerializeField] private InventorySlot slotPrefab;
    [SerializeField] private Transform content;

    private GenericObjectPool<InventorySlot> _slotPool;
    private readonly List<InventorySlot> _active = new();

    private async void Awake()
    {
        _slotPool = new GenericObjectPool<InventorySlot>(slotPrefab, content,
            new PoolConfig { initialSize = 20, maxSize = 100 });
        await _slotPool.PreloadAsync();
    }

    public void Refresh(IList<ItemData> items)
    {
        foreach (var slot in _active) _slotPool.Release(slot);
        _active.Clear();

        foreach (var item in items)
        {
            var slot = _slotPool.Get();
            if (slot == null) break;
            slot.Setup(item);
            _active.Add(slot);
        }
    }
}
```

### Örnek D: Sahne Manifest'i ile Geçiş

```csharp
public async void LoadNextLevel(string sceneName, AssetManifestSO nextManifest)
{
    var loader = new SceneResourceLoader(ResourceSystemBootstrap.Instance);

    await loader.LoadSceneAsync(sceneName, nextManifest, options: new SceneLoadOptions
    {
        WaitForPreload         = true,
        MinLoadingScreenMs     = 1000,
        UnloadPreviousManifest = true,
        TrimPoolsOnTransition  = true
    });
}
```

---

## 12. Sık Yapılan Hatalar

### ❌ Hata 1: OnDespawn İçinde Destroy Çağırmak
```csharp
// YANLIŞ
public void OnDespawn() => Destroy(gameObject);

// DOĞRU
public void OnDespawn()
{
    _rb.velocity = Vector3.zero; // Sadece state sıfırlayın
}
```

### ❌ Hata 2: Pool'u Dispose Etmeden Sahneden Çıkmak
```csharp
// DOĞRU
private void OnDestroy()
{
    _pool?.Dispose();
    _registry?.Dispose();
}
```

### ❌ Hata 3: Update() İçinde TrimIdle() Çağırmak
```csharp
// YANLIŞ — her frame O(n) kuyruk araması
void Update() => _pool.TrimIdle();

// DOĞRU — 30-60 saniyede bir çağırın
void Start() => InvokeRepeating(nameof(DoTrim), 30f, 30f);
void DoTrim() => _pool.TrimIdle();
```

### ❌ Hata 4: PoolHandle'ı Sınıf Seviyesinde Saklamak
```csharp
// YANLIŞ — using bloğu dışına kaçar, dispose unutulabilir
private PoolHandle<Bullet> _savedHandle;

// DOĞRU — Kısa ömürlü scoped işlemlerde using var kullanın
using var handle = pool.GetHandle();
```

### ❌ Hata 5: Arka Planda Task.Run ile Prefab Yaratmaya Çalışmak
```csharp
// YANLIŞ — Unity API'leri arka plan thread'inde çağrılamaz (Crash)
Task.Run(() => Instantiate(prefab));

// DOĞRU — Main thread async döngüsü kullanın
for (int i = 0; i < count; i++) {
    Instantiate(prefab);
    await Task.Yield();
}
```

---

## 13. Performans Notları

1. **Sıfır Reflection:** `PoolRegistry` tamamen `IPool` arayüzü ile çalıştığından toplu preload ve trim işlemlerinde GC maliyeti sıfırdır.
2. **Main-Thread Uyumu:** Tüm pool ve Addressables yüklemeleri Unity ana iş parçacığında kontrollü batch'ler halinde yapılır.
3. **Monotonic Zaman:** 64-bit `MonotonicTime` sayesinde aylar süren çalışma sürelerinde bile zaman taşması yaşanmaz.
4. **Editor Yalıtımı:** Tüm editor sınıfları bağımsız `ResourceSystem.Editor.asmdef` assembly'sinde bulunur; oyun build'ine gereksiz kod dahil edilmez.

---

> **Versiyon:** 2.0  
> **Assembly'ler:** `ResourceSystem` · `ResourceSystem.Editor` · `ResourceSystem.Tests`
