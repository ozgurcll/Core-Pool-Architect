# ResourceSystem — Tam Dokümantasyon
### Generic Object Pool & Resource Manager · Unity C# · Addressables

---

> **Bu doküman kime göre yazıldı?**
> Unity bilen, C# bilen ama bu sistemi ilk defa kuracak olan birine.
> "Bu ne işe yarıyor, neden böyle yapıldı, ben nasıl kullanacağım" sorularına cevap verir.
> Kod yorumlarını tekrar etmez, **neden** sorusunu cevaplar.

---

## İçindekiler

1. [Sistem Neden Var?](#1-sistem-neden-var)
2. [Mimari Haritası](#2-mimari-haritası)
3. [Core Katmanı](#3-core-katmanı)
   - IPoolable
   - PoolConfig
   - PoolHandle
   - GenericObjectPool
   - PoolRegistry
   - PoolWarmupStrategy
4. [Memory Katmanı](#4-memory-katmanı)
   - MemoryBudget
   - MemoryMonitor
   - MemoryPressureHandler
   - UnloadScheduler
5. [Addressables Katmanı](#5-addressables-katmanı)
   - AssetEntry & AssetHandle
   - AddressablesLoader
   - AssetManifestSO
   - AddressablesPreloader
   - AssetHandleTracker
6. [Diagnostics Katmanı](#6-diagnostics-katmanı)
7. [Bootstrap Katmanı](#7-bootstrap-katmanı)
8. [Editor Araçları](#8-editor-araçları)
9. [Test Suite](#9-test-suite)
10. [Kurulum Rehberi](#10-kurulum-rehberi)
11. [Sık Kullanım Örnekleri](#11-sık-kullanım-örnekleri)
12. [Sık Yapılan Hatalar](#12-sık-yapılan-hatalar)
13. [Performans Notları](#13-performans-notları)

---

## 1. Sistem Neden Var?

### Problem 1: Instantiate/Destroy döngüsü GC patlatır

Unity'de bir mermi ateşlendiğinde çoğu proje şunu yapar:

```csharp
// YANLIŞ — her ateşte yeni obje yaratır
var bullet = Instantiate(bulletPrefab);
// ...
Destroy(bullet); // GC baskısı oluşturur
```

Bunu saniyede 60 kez yaparsanız, Garbage Collector birikiyor ve bir noktada **frame spike** atar. Yani oyun 1-2 frame donuyor. Competitive oyunlarda bu ölüm demek.

**Çözüm: Object Pool.** Objeyi bir kez yarat, kullan, geri koy, tekrar kullan.

```
[Havuz] → Get() → [Oyun kodu kullanıyor] → Release() → [Havuz]
```

GC baskısı: sıfır. Spike: yok.

---

### Problem 2: Sahne geçişlerinde asset yönetimi kaos

Büyük bir harita açıyorsunuz. Haritanın texture'ları, ses dosyaları, prefabları var. Bunları:
- Ne zaman yükleyeceksiniz?
- Yükleme sırasında kullanıcıya ne göstereceksiniz?
- Bellek dolunca neyi atacaksınız?
- Kritik asset yüklenemezse ne yapacaksınız?

Bu soruları cevapsız bırakan projeler büyüdükçe çöker. Bu sistem hepsini çözer.

---

### Problem 3: Mobil cihazlarda bellek limiti

iPhone 12'nin kullanılabilir RAM'i yaklaşık 2.5 GB. Android'de 1 GB'lık cihazlar hâlâ piyasada. Oyununuz fazla bellek kullanırsa iOS sizi **sessizce öldürür** (sistem app'ı kapatır, crash log bırakmaz bile).

Bu sistem belleği sürekli izler, baskı arttığında **öncelik sırasına göre** asset'leri otomatik temizler.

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
│   (Her şeyi ayağa kaldırır, sahne geçişlerini yönetir)      │
└──────┬──────────────┬──────────────────────────┬────────────┘
       │              │                          │
┌──────▼──────┐ ┌─────▼──────────┐ ┌────────────▼────────────┐
│    CORE     │ │    MEMORY      │ │      ADDRESSABLES        │
│             │ │                │ │                          │
│ IPoolable   │ │ MemoryBudget   │ │ AssetEntry               │
│ PoolConfig  │ │ MemoryMonitor  │ │ AddressablesLoader       │
│ PoolHandle  │ │ PressureHandler│ │ AssetManifestSO          │
│ ObjectPool  │ │ UnloadScheduler│ │ AddressablesPreloader    │
│ PoolRegistry│ │                │ │ AssetHandleTracker       │
│ WarmupStrat.│ │                │ │                          │
└──────┬──────┘ └─────┬──────────┘ └────────────┬────────────┘
       │              │                          │
┌──────▼──────────────▼──────────────────────────▼────────────┐
│                   DIAGNOSTICS                                │
│   PoolDiagnostics · ResourceProfiler · MemorySnapshot       │
│   (Tüm katmanları izler, Editor pencerelere veri sağlar)    │
└─────────────────────────────────────────────────────────────┘
```

**Bağımlılık yönü:** Üst katmanlar alt katmanları kullanır, alt katmanlar üst katmanları bilmez. Bu sayede her katmanı bağımsız test edebilirsiniz.

---

## 3. Core Katmanı

Pool sisteminin çekirdeği. Diğer hiçbir şeye bağımlı değil — Addressables da yok, Memory da yok.

---

### `IPoolable` — Havuza girebilmenin bilet fiyatı

**Dosya:** `Core/IPoolable.cs`

Pool'dan alınıp geri verilebilmek için her objenin bu interface'i uygulaması gerekir.

```csharp
public interface IPoolable
{
    void OnSpawn();     // Havuzdan çıkarılınca — "hayata dön"
    void OnDespawn();   // Havuza iadede — "uyu"
    bool IsValid { get; } // Hâlâ sağlıklı mı?
}
```

**Neden `IsValid` var?**

Bir objeyi havuza iade ettiniz. Sonra başka bir kod hatayla o objeyi `Destroy` etti. Bir sonraki `Get()` çağrısında havuz bu null/bozuk objeyi size vermek zorunda kalır. `IsValid` bunu önler — pool her çıkarımda kontrol eder, bozuksa çöpe atar.

**Uygulama örneği:**

```csharp
public class Bullet : MonoBehaviour, IPoolable
{
    private Rigidbody _rb;
    private float _timer;

    // IsValid: GameObject yok edilmediyse ve Rigidbody bozulmadıysa geçerli
    public bool IsValid => this != null && gameObject != null;

    public void OnSpawn()
    {
        _timer = 5f;
        _rb = GetComponent<Rigidbody>();
        _rb.velocity = transform.forward * 20f;
        // Ses çal, efekt aç, vb.
    }

    public void OnDespawn()
    {
        _rb.velocity = Vector3.zero;
        // Event unsub, coroutine durdur, state sıfırla
    }
}
```

**Dikkat:** `OnDespawn` içinde asla `Destroy` çağırmayın. Obje zaten havuza geri dönüyor.

---

**Genişletilmiş interface'ler:**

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

    public void OnSpawn() { /* varsayılan spawn */ }

    public void OnSpawn(BulletContext ctx)
    {
        _damage = ctx.Damage;
        _rb.velocity = ctx.Direction * 20f;
    }
}

// Kullanım:
var bullet = pool.Get(new BulletContext { Damage = 50, Direction = fireDir });
```

---

### `PoolConfig` — Havuzun davranışını belirler

**Dosya:** `Core/PoolConfig.cs`

İki formu var: Inspector'dan düzenlenebilen **ScriptableObject** ve kod içinde kullanılabilen **struct**.

**ScriptableObject versiyonu:**

Inspector'da her pool tipi için ayrı bir `.asset` dosyası oluşturursunuz:
`Assets/Configs/PoolConfig_Bullet.asset`

```
Create > ResourceSystem > Pool Config
```

**Struct versiyonu (hızlı prototipleme):**

```csharp
var config = PoolConfig.Default; // Makul varsayılanlar
config.initialSize = 50;
config.maxSize = 200;
```

**Ayarların anlamı:**

| Ayar | Ne yapar | Ne zaman değiştirirsiniz |
|---|---|---|
| `initialSize` | Sahne yüklenirken önceden yaratılan obje sayısı | Ne kadar büyük ayarlarsanız yükleme o kadar uzar ama ilk frame o kadar hızlı olur |
| `maxSize` | Havuzun tutabileceği maksimum obje (0 = sınırsız) | Sınırsız bırakırsanız bellek patlar. Her zaman bir limit koyun |
| `autoExpand` | Havuz dolunca otomatik büyüsün mü? | Genellikle true. False yaparsanız Get() null döner |
| `expandStep` | Büyürken kaç obje eklensin | 1 = lazy, 10 = eager. Genellikle 3-5 iyi |
| `createIfEmpty` | Havuz boşken yeni obje üretilsin mi | Genellikle true. False yaparsanız null alabilirsiniz |
| `idleTimeoutSeconds` | Bu süre bekleyen objeler trim adayı olur | 120 saniye iyi bir değer. Aktif kullanılmayan objeleri atar |
| `minRetainSize` | TrimTo'nun inmeyeceği minimum | Warm-up maliyetini sıfırlamaz |

---

### `PoolHandle<T>` — Otomatik iade mekanizması

**Dosya:** `Core/PoolHandle.cs`

Object pool'un en büyük tehlikesi şudur: objeyi alırsınız, kullanırsınız, ama iade etmeyi unutursunuz. Zaman içinde havuz kurur, oyun null döndürmeye başlar.

`PoolHandle<T>` bunu C#'ın `using` mekanizması ile çözer:

```csharp
// "using" bloğu bittiğinde Dispose() otomatik çağrılır
// Dispose() → pool.Release() demek
using var handle = pool.GetHandle();

if (!handle) return; // null kontrolü — implicit bool cast

handle.Value.transform.position = spawnPoint;
// Blok bitince otomatik iade — unutma riski sıfır
```

**Ne zaman handle, ne zaman doğrudan Get()?**

```csharp
// Handle kullanın — kısa süreli, belirli bir kapsam içinde kullanılıyorsa
using var bullet = pool.GetHandle();

// Doğrudan Get() kullanın — objenin ne zaman biteceği belli değilse
// (ör: düşman öldüğünde iade edilecek)
var enemy = pool.Get();
// ... düşman sınıfı kendi kendine Release çağırır
```

**Batch handle — aynı anda çok sayıda obje:**

```csharp
// 10 mervi aynı anda havuzdan al
using var batch = pool.GetBatchHandle(10);

for (int i = 0; i < batch.Count; i++)
{
    batch[i].transform.position = spawnPoints[i];
}
// Blok bitince 10'u da iade edilir
```

---

### `GenericObjectPool<T>` — Sistemin kalbi

**Dosya:** `Core/GenericObjectPool.cs`  
**Boyut:** 560 satır — sistemin en büyük dosyası

Bu sınıf tüm pool mantığını barındırır. Ayrıntılı anlatım:

---

#### Oluşturma

```csharp
// Temel kullanım
var pool = new GenericObjectPool<Bullet>(
    prefab: bulletPrefab,
    parent: transform,           // Pool objelerinin parent'ı
    config: PoolConfig.Default,
    poolId: "BulletPool"         // Diagnostics için — benzersiz olsun
);
```

`parent` neden önemli? Havuzdaki (kullanılmayan) objeler bu transform'un altında durur. Sahne hierarchy'sini temiz tutar. Genellikle bir `[PoolRoot]` GameObject oluşturup ona bağlarsınız.

---

#### Preload — önceden doldurma

```csharp
// Sahne yüklenirken çağırın — blocking değil
private async void Awake()
{
    // Progress: yükleme ekranı bar'ını güncelleyebilirsiniz
    var progress = new Progress<float>(p => loadingBar.fillAmount = p);

    await pool.PreloadAsync(progress);
    // Artık 'initialSize' kadar obje hazır, ilk Get() anında return eder
}
```

**Neden async?** 100 obje yaratmak 100 `Instantiate` demek. Bunları tek frame'de yaparsanız oyun donuverir. Async versiyonu her frame'de `preloadBatchPerFrame` kadar yaratır — kullanıcı farkı görmez.

**WarmUp vs PreloadAsync:**

```csharp
// WarmUp: senkron, bloklar — küçük sayılar için OK
pool.WarmUp(5);

// PreloadAsync: asenkron, frame'e nefes aldırır — büyük sayılar için
await pool.PreloadAsync();

// WarmUpAsync: asenkron ama var olan havuzu büyütür
await pool.WarmUpAsync(minimumSize: 20);
```

---

#### Get() — havuzdan obje al

```csharp
var bullet = pool.Get();

if (bullet == null)
{
    // Havuz dolu ve autoExpand=false, VEYA maxSize aşıldı
    // Bunu handle edin!
    Debug.LogWarning("Havuz tükendi!");
    return;
}

bullet.transform.SetPositionAndRotation(firePos, fireRot);
```

**Async Get — koşul bekler:**

```csharp
// "Bir obje serbest kalana kadar bekle" senaryosu
var bullet = await pool.GetAsync(
    waitCondition: () => pool.AvailableCount > 0,
    timeoutMs: 3000
);
```

---

#### Release() — havuza iade et

```csharp
// Manuel iade
pool.Release(bullet);

// Tüm kullanımdakileri iade et (sahne temizliği, level reset)
pool.ReleaseAll();
```

---

#### Events — havuzu dinleyin

```csharp
pool.OnSpawned         += obj => Debug.Log($"Spawn: {obj.name}");
pool.OnReleased        += obj => Debug.Log($"Release: {obj.name}");
pool.OnPreloadComplete += ()  => Debug.Log("Preload bitti!");
pool.OnStatsUpdated    += stats => UpdateUI(stats);

// Kapasite değişince — UI güncelleme için
pool.OnCapacityChanged += (available, inUse) =>
    poolBar.fillAmount = (float)inUse / (inUse + available);
```

---

#### Trim — bellek tasarrufu

```csharp
// Havuzu 10 objeye düşür (minRetainSize'ın altına inmez)
pool.TrimTo(10);

// Zaman aşımına uğrayan objeleri temizle
// Her 30 saniyede bir çağırın (Update'e koymayın, pahalı!)
pool.TrimIdle();
```

---

#### Dispose — havuzu kapat

```csharp
// MonoBehaviour'ın OnDestroy'unda her zaman çağırın
private void OnDestroy()
{
    _pool?.Dispose();
}
```

`Dispose` şunu yapar: tüm objeleri iade eder → tüm GameObject'leri destroy eder → belleği serbest bırakır → PoolDiagnostics'ten kaydını siler.

---

#### İstatistikler

```csharp
var stats = pool.GetStats();

Debug.Log($"Mevcut: {stats.Available}");
Debug.Log($"Kullanımda: {stats.InUse}");
Debug.Log($"Toplam: {stats.Total}");
Debug.Log($"Toplam spawn sayısı: {stats.TotalSpawned}");
Debug.Log($"Doluluk oranı: {stats.FillRatio:P0}");  // %75 gibi
Debug.Log($"Invalid culled: {stats.TotalInvalidCulled}");  // Bozuk obje sayısı
```

---

### `PoolRegistry` — çoklu pool yönetimi

**Dosya:** `Core/PoolRegistry.cs`

Tek tip için tek pool yeterli. Ama çoğu oyunda onlarca farklı pool tipi var. Registry hepsini tek noktadan yönetir.

```csharp
// Oluştur
var registry = new PoolRegistry(parentTransform);

// Kaydet — her tip için ayrı config
registry.Register(goblinPrefab,  new PoolConfig { initialSize = 20 });
registry.Register(trollPrefab,   new PoolConfig { initialSize = 5  });
registry.Register(dragonPrefab,  new PoolConfig { initialSize = 1  });

// Tümünü preload et
await registry.PreloadAllAsync(progress);

// Kullan — tip güvenli, cast yok
var goblin = registry.Get<GoblinEnemy>();
var troll  = registry.Get<TrollEnemy>();

// İade
registry.Release(goblin);

// Sahne geçişinde hepsini temizle
registry.ReleaseAll();
registry.TrimAll(targetSize: 0);
```

**Registry + handle:**

```csharp
using var dragon = registry.GetHandle<DragonEnemy>();
if (!dragon) return;
dragon.Value.AttackPlayer();
// Blok bitince otomatik iade
```

---

### `PoolWarmupStrategy` — akıllı yükleme sıralaması

**Dosya:** `Core/PoolWarmupStrategy.cs`

Bir sahne yüklenirken birden fazla pool'u hazırlamanız gerekir. Basitçe hepsini aynı anda preload ederseniz ne olur? İşlemci çıldırır, yükleme ekranı takılır.

`PoolWarmupStrategy` hangi pool'un ne zaman, nasıl yükleneceğini belirler.

**5 farklı mod:**

```
Parallel         — Hepsini aynı anda. En hızlı, en yüksek CPU spike.
Sequential       — Birer birer. Yavaş ama düşük CPU.
PriorityOrdered  — Critical önce sıralı, geri kalanlar parallel. ÖNERİLEN.
Batched          — Gruplar halinde, gruplar arası 1 frame bekleme.
LoadingScreenSynced — Yükleme barıyla senkron, %80'de bitir.
```

**Kullanım:**

```csharp
var strategy = new PoolWarmupStrategy(WarmupMode.PriorityOrdered);

// Her pool için öncelik ve minimum boyut belirtin
strategy
    .Add(bulletPool,  minSize: 50, priority: 10, critical: true)  // Oyun başlamadan hazır olmalı
    .Add(vfxPool,     minSize: 20, priority: 30)
    .Add(enemyPool,   minSize: 10, priority: 50)
    .Add(dekorPool,   minSize: 5,  priority: 100);                 // Sonra da olur

// Event'leri bağla
strategy.OnPoolWarmedUp += poolId => Debug.Log($"Hazır: {poolId}");
strategy.OnPoolFailed   += poolId => Debug.LogError($"Başarısız: {poolId}");

// Çalıştır
await strategy.ExecuteAsync(loadingBarProgress, cancellationToken);
```

**Öncelik mantığı:** `priority` sayısı düşüklerse, o pool önce yüklenir. Oyunun başlaması için kritik olan şeylere düşük sayı verin (10, 20), dekor/ses gibi bekleyebilecek şeylere yüksek sayı (100, 200).

---

## 4. Memory Katmanı

Bellek yönetimi. Asset'lerin ne zaman unload edileceğini, hangi sırayla temizleneceğini ve baskı altında nasıl tepki verileceğini yönetir.

---

### `MemoryBudget` — platform bazlı bütçe

**Dosya:** `Memory/MemoryBudget.cs`

Her platform farklı. Bir PC için 512 MB'lık asset bütçesi normalken, düşük uçlu Android için bu ölüm demek.

```
Create > ResourceSystem > Memory Budget
```

**Tier sistemi:**

```
Low    (< 2 GB RAM cihazlar) → 128 MB bütçe
Medium (3-4 GB RAM)          → 256 MB bütçe
High   (4+ GB RAM / PC)      → 512 MB bütçe
Custom (manuel)              → Siz belirleyin
```

`overrideTier = Custom` bırakırsanız sistem otomatik `SystemInfo.systemMemorySize`'a bakarak tier'ı kendisi seçer.

**Baskı eşikleri:**

```
warningRatio   = 0.70  → %70 dolunca Low assetleri unload etmeye başla
criticalRatio  = 0.85  → %85'te Normal assetleri de temizle
emergencyRatio = 0.95  → %95'te her şeyi fırla, GC çağır
```

**İpucu:** `pressureCooldownSeconds = 5` değerini çok düşürmeyip. Her dakika 10 kez unload/reload döngüsüne girip performansı mahvedebilirsiniz.

---

### `MemoryMonitor` — sürekli izleme

**Dosya:** `Memory/MemoryMonitor.cs`

Arka planda çalışan ve belleği düzenli aralıklarla ölçen sistem. Saniyede yaklaşık 0.5 kez (monitorIntervalSeconds = 2 varsayılan) örnek alır.

```csharp
var monitor = new MemoryMonitor(
    budget: memoryBudgetSO,
    assetBytesProvider: () => tracker.TotalEstimatedBytes // Asset boyutunu nereden okuyacağını söyle
);

// Olaylara bağlan
monitor.OnSample        += sample => UpdateDebugOverlay(sample);
monitor.OnPressureChanged += (level, sample) =>
{
    Debug.LogWarning($"Baskı artı: {level} — {sample.BudgetRatio:P0}");
};
monitor.OnPressureRelieved += level =>
{
    Debug.Log($"Baskı azaldı: {level}");
};

monitor.Start(); // Arka plan döngüsü başlar
```

**Anlık örnek (monitor çalışmıyorken bile):**

```csharp
var sample = monitor.TakeSample();
Debug.Log($"Şu an: {sample.TotalMB} MB kullanılıyor");
Debug.Log($"Asset bütçesi: {sample.BudgetRatio:P0} dolu");
```

**Trend analizi — sızıntı tespiti için:**

```csharp
// Son 60 örneğe bakarak byte/saniye artışını hesapla
float trend = monitor.GetMemoryTrendBytesPerSecond(lastNSamples: 60);

if (trend > 1024 * 1024) // 1 MB/sn artış
    Debug.LogWarning("Potansiyel bellek sızıntısı!");

// "Bu gidişle bütçe ne zaman dolar?"
float seconds = monitor.EstimateSecondsUntilBudgetFull();
Debug.Log($"Tahmini dolma: {seconds:F0} saniye");
```

---

### `MemoryPressureHandler` — baskıya tepki

**Dosya:** `Memory/MemoryPressureHandler.cs`

Monitor'ün "baskı var!" dediği anda ne yapılacağını belirler.

```csharp
var handler = new MemoryPressureHandler(
    monitor:       monitor,
    scheduler:     scheduler,
    poolRegistry:  pools,
    config:        PressureResponseConfig.Default
);

handler.Enable();
```

**Varsayılan tepkiler:**

```
Warning   → Preload seviyesindeki assetleri unload et
Critical  → Low + Normal'i temizle, pool'ları trim et
Emergency → Her şeyi temizle, GC.Collect çağır, UnloadUnusedAssets çalıştır
```

**Özel tepki eklemek:**

```csharp
handler
    .OnPressure(MemoryPressureLevel.Warning, sample =>
    {
        // Arka plan müziği kalitesini düşür
        audioManager.SetQuality(AudioQuality.Low);
    })
    .OnPressure(MemoryPressureLevel.Critical, sample =>
    {
        // Uzak mesafedeki objeleri gizle
        lodSystem.SetMaxDistance(50f);
    })
    .OnPressure(MemoryPressureLevel.Emergency, sample =>
    {
        // Son çare: oyuncuya bildir
        hudManager.ShowMemoryWarning();
    });
```

---

### `UnloadScheduler` — neyi önce atarız?

**Dosya:** `Memory/UnloadScheduler.cs`

Asset'leri rastgele atmak değil, en az değerlileri önce atmak. 4 farklı strateji:

---

**Strateji 1: Öncelik bazlı** (en basit, en güvenli)

```csharp
// LoadPriority.Low ve üstü (yani Preload dahil) olan,
// ref count = 0, Critical olmayan assetleri temizle
int unloaded = scheduler.UnloadByPriority(LoadPriority.Low);
Debug.Log($"{unloaded} asset temizlendi.");
```

---

**Strateji 2: LRU — en az kullanılan** (akıllıca)

```csharp
// Son erişim zamanına bakarak en eski 10'unu bırak, geri kalanını at
int unloaded = scheduler.UnloadLRU(keepCount: 10);
```

Bu strateji şunu yapar: hangi assetlere son 5 dakikadır dokunulmamış? Onları at. Oyuncu o bölgeye giderse zaten tekrar yüklenir.

---

**Strateji 3: Boyut bazlı** (en hızlı bellek geri kazanımı)

```csharp
// 100 MB boşalt — en büyük assetlerden başla
int unloaded = scheduler.UnloadToTarget(targetBytes: 100 * 1024 * 1024);
```

---

**Strateji 4: Composite skor** (öncelik + yaş + boyut, en akıllı)

```csharp
// Skor = öncelik_puanı + yaş_puanı + boyut_puanı
// En yüksek skorlu = en az değerli = önce at
int unloaded = scheduler.UnloadComposite(
    maxCount: 20,                            // En fazla 20 at
    targetBytes: 50 * 1024 * 1024            // Veya 50 MB boşalınca dur
);
```

**Ne kadar boşaltabilirim?**

```csharp
long reclaimable = scheduler.GetReclaimableBytes();
Debug.Log($"Silinebilir: {reclaimable / (1024*1024)} MB");

int candidateCount = scheduler.GetCandidateCount(LoadPriority.Low);
Debug.Log($"Low priority aday: {candidateCount}");
```

---

## 5. Addressables Katmanı

Asset yükleme/boşaltma motoru. Unity'nin Addressables sisteminin üstüne oturan güvenlik katmanı.

---

### `AssetEntry` ve `AssetHandle<T>`

**Dosya:** `Addressables/AssetEntry.cs`

**`AssetEntry`** sistem içinde kullanılan iç kayıt. Siz bunu doğrudan görmezsiniz.

**`AssetHandle<T>`** size dönen tip-güvenli referans. Tam olarak `PoolHandle<T>` gibi çalışır:

```csharp
// using ile otomatik Release
using var texture = await resourceManager.LoadAsync<Texture2D>("Textures/HeroPortrait");

if (!texture) // Yükleme başarısız
    return;

portrait.texture = texture.Asset; // implicit cast de çalışır: portrait.texture = texture;
// Blok bitince ref count düşer, gerekirse unload başlar
```

**LoadPriority — neyi ne zaman atalım:**

```
Critical  (0) — Asla unload edilmez. UI elementleri, ana karakter.
High      (1) — Aktif sahnede. Sahne geçişinde unload.
Normal    (2) — Standart. Bellek baskısında unload adayı.
Low       (3) — Dekor, arka plan. Erken unload adayı.
Preload   (4) — Sadece önden yüklenen. Hemen silinebilir.
```

**Sayısal değer küçüldükçe öncelik artar.** Critical = 0 yani hiç silinmez.

---

### `AddressablesLoader` — yükleme motoru

**Dosya:** `Addressables/AddressablesLoader.cs`

Ham Addressables API'sinin üstüne retry, timeout ve concurrent limit ekleyen katman.

```csharp
var loader = new AddressablesLoader(new LoaderConfig
{
    maxConcurrentLoads = 4,   // Aynı anda max 4 yükleme
    retryCount         = 2,   // Başarısız olursa 2 kez tekrar dene
    retryDelayMs       = 500, // Denemeler arası 500ms bekle
    timeoutMs          = 10000, // 10 saniye içinde bitmezse fail
    useFallback        = true  // Başarısız olursa fallback asset kullan
});

// Fallback kaydet — asset yüklenemezse bunu kullan
loader.RegisterFallback<Texture2D>(defaultTexture);
loader.RegisterFallback<AudioClip>(silenceClip);
```

**Neden `maxConcurrentLoads`?**

Mobil cihazlarda 8 dosyayı aynı anda okumak disk I/O'yu patlatır. 4 sınırı genellikle optimal nokta.

**Neden retry?**

Mobil ağlarda (uzak yükleme) paket kayıpları olabilir. Retry bu durumlarda can kurtarır.

**İstatistikler:**

```csharp
Debug.Log(loader.GetStatsString());
// "Loads:150 | Failures:2 | Retries:5 | AvgMs:234.5"
```

---

### `AssetManifestSO` — sahne asset listesi

**Dosya:** `Addressables/AssetManifestSO.cs`

Her sahne için bir manifest oluşturursunuz. "Bu sahnede şu asset'ler lazım, şu öncelikte yükle, sahne bitince şunları unut."

```
Create > ResourceSystem > Asset Manifest
```

Inspector'da görünümü:

```
Scene Name: GameLevel_01
Version: 1

Entries:
┌────────────────────────┬──────────┬─────────┬──────────┬──────────┐
│ Key                    │ Priority │ Preload │ Exit Uld │ Blocking │
├────────────────────────┼──────────┼─────────┼──────────┼──────────┤
│ Levels/01/Terrain      │ Critical │   ✓     │    ✓     │    ✓     │
│ Levels/01/Player       │ Critical │   ✓     │    ✓     │    ✓     │
│ Enemies/Goblin         │ High     │   ✓     │    ✓     │          │
│ Enemies/Troll          │ High     │   ✓     │    ✓     │          │
│ Props/Trees            │ Normal   │   ✓     │    ✓     │          │
│ Audio/BGM_Level01      │ Low      │   ✓     │    ✓     │          │
│ VFX/ExplosionBig       │ Preload  │   ✓     │    ✓     │          │
└────────────────────────┴──────────┴─────────┴──────────┴──────────┘
```

**Blocking nedir?**

`blocking = true` olan bir asset yüklenemezse ve `failFastOnCritical = true` ise sahne yükleme tamamen durur. "Terrain olmadan oyun açılamaz" gibi kritik durumlar için.

**Blocking olmayan Critical?**

Critical ama blocking değil = önce yükle ama yüklenemezse devam et. "Karakter modeli güzel ama yedek model de var" senaryosu.

---

### `AddressablesPreloader` — manifest driver yükleme

**Dosya:** `Addressables/AddressablesPreloader.cs`

Manifest'teki tüm asset'leri akıllıca yükleyen koordinatör.

```csharp
var preloader = new AddressablesPreloader(loader, tracker);

// Olayları bağla
preloader.OnEntryLoaded += key => Debug.Log($"✓ {key}");
preloader.OnEntryFailed += (key, err) => Debug.LogError($"✗ {key}: {err}");
preloader.OnPreloadComplete += result => Debug.Log($"Sonuç: {result}");

// Yükle
var result = await preloader.PreloadManifestAsync(
    manifest:  level01Manifest,
    progress:  loadingBarProgress,
    ct:        cancellationToken
);

if (!result.FullSuccess)
    Debug.LogWarning($"{result.Failed} asset yüklenemedi!");

Debug.Log($"Süre: {result.TotalMs:F0}ms");
```

**Yükleme sırası:**
1. Critical → tek tek sıralı (blocking kontrolü burada)
2. High → paralel
3. Normal → paralel
4. Low / Preload → paralel, arka planda

**Sahne çıkışında temizlik:**

```csharp
// Sahne değişince bir sonraki manifest yüklemeden önce:
preloader.UnloadManifest(currentManifest);
// manifest'teki unloadOnSceneExit=true olan assetler serbest bırakılır
```

---

### `AssetHandleTracker` — ref counting merkezi

**Dosya:** `Addressables/AssetHandleTracker.cs`

Her asset için kaç referans var, ne zaman erişildi, toplam boyut ne — bunları takip eder.

```csharp
// Asset var mı kontrol
bool loaded = tracker.IsLoaded("Textures/Hero");

// Tüm sıfır ref'li assetler (unload adayları)
foreach (var entry in tracker.GetWithZeroRefs())
    Debug.Log($"Silinebilir: {entry.Key} ({entry.EstimatedMB}MB)");

// Özet
Debug.Log(tracker.GetSummary());
// "Tracker: 45 loaded | 2 loading | 0 failed | 23 active refs | ~180MB"
```

---

## 6. Diagnostics Katmanı

Sistemin gözleri. Çalışma zamanında ne olduğunu görmenizi sağlar.

---

### `PoolDiagnostics` — global pool kaydı

**Dosya:** `Diagnostics/PoolDiagnostics.cs`

`GenericObjectPool` her oluşturulduğunda kendini otomatik kaydeder. Siz elle bir şey yapmanıza gerek yok.

```csharp
// Tüm pool istatistiklerini al
var allStats = PoolDiagnostics.GetAllStats();

// Kaç pool var
Debug.Log($"Aktif pool sayısı: {PoolDiagnostics.RegisteredPoolCount}");

// Toplam kullanımda obje
Debug.Log($"Toplam in-use: {PoolDiagnostics.GetTotalInUse()}");

// %90'ın üstünde dolu olanlar → kapasite artırılmalı
var overloaded = PoolDiagnostics.GetOverutilized(threshold: 0.9f);
foreach (var s in overloaded)
    Debug.LogWarning($"{s.PoolId} dolu! Fill: {s.FillRatio:P0}");

// Hiç kullanılmayanlar → gereksiz preload maliyeti
var unused = PoolDiagnostics.GetUnusedPools();

// Tümünü konsola yaz — debug için
PoolDiagnostics.LogAll();

// Anlık global snapshot
var snapshot = PoolDiagnostics.TakeSnapshot();
Debug.Log(snapshot.ToString());
```

---

### `ResourceProfiler` — frame bazlı profilleme

**Dosya:** `Diagnostics/ResourceProfiler.cs`

Her frame'deki pool ve bellek verisini ring buffer'a kaydeder. 300 frame = ~5 saniye geçmişi.

```csharp
var profiler = new ResourceProfiler
{
    HistorySize     = 300,
    IsEnabled       = true,
    TrackGfxMemory  = false  // GPU sorgusu pahalı, sadece gerektiğinde açın
};

// Update() içinde çağırın
private void Update()
{
    profiler.Tick();
}

// Analiz
float avgSpawns = profiler.GetAverageSpawnsPerFrame(lastN: 60);
long  peakRam   = profiler.GetPeakManagedMemory(lastN: 60);

// CSV export — Excel'de analiz için
string csv = profiler.ExportCSV();
File.WriteAllText("profil.csv", csv);
```

**Ne zaman kullanılır?** Framerate spike'ları araştırırken. "Her 10 saniyede bir spawn sayısı aniden artıyor" gibi pattern'leri bulursunuz.

---

### `MemorySnapshot` — zengin bellek görüntüsü

**Dosya:** `Diagnostics/MemorySnapshot.cs`

Belirli bir andaki tam bellek durumu. Sızıntı tespiti için diff desteği var.

```csharp
// Sahne yüklenmeden önce snapshot al
var before = MemorySnapshot.Capture(
    assetBudget: budget.GetBudgetBytes(),
    assetUsed:   tracker.TotalEstimatedBytes,
    loadedCount: tracker.LoadedCount,
    // ...
);

// Sahne yüklendi, bir süre oynadınız
// Snapshot tekrar al
var after = /* ... */;

// Fark ne?
var diff = before.DiffWith(after);
Debug.Log(diff.ToString());
// "Diff [100→500] ManagedΔ:+15360KB | AssetsΔ:+45MB | LoadedΔ:+12"

if (diff.HasMemoryLeak)
    Debug.LogError("⚠ Potansiyel bellek sızıntısı! 10MB+ artış tespit edildi.");
```

---

## 7. Bootstrap Katmanı

Her şeyi ayağa kaldıran ve birbirine bağlayan katman. "Orkestra şefi" gibi düşünün.

---

### `ResourceSystemBootstrap`

**Dosya:** `Bootstrap/ResourceSystemBootstrap.cs`

Hierarchy'de bir boş GameObject oluşturun, bu bileşeni ekleyin, Inspector'dan yapılandırın.

**Inspector alanları:**

```
Memory Budget SO   → MemoryBudget asset'inizi sürükleyin
Initial Manifest   → Oyunun ilk açıldığında yüklenecek manifest
Loader Config      → maxConcurrentLoads, retry vb.
Don't Destroy OnLoad → Sahneler arası yaşaması için
Auto Start Monitor → true bırakın
Verbose Bootstrap  → Geliştirme sırasında true, release'de false
```

**Başlatma sırası (otomatik):**

```
1. MemoryBudget → tier detection
2. AddressablesLoader → yükleme motoru hazır
3. AssetHandleTracker → ref counting hazır
4. AddressablesPreloader → manifest yükleme hazır
5. PoolRegistry → pool yönetimi hazır
6. UnloadScheduler → temizlik mantığı hazır
7. MemoryMonitor → arka plan izleme başlar
8. MemoryPressureHandler → baskı tepkileri aktif
9. ResourceProfiler → frame kaydı başlar
10. Initial Manifest → ilk asset'ler yüklenir
11. OnSystemReady event → oyun başlayabilir
```

**Oyun kodunuzda nasıl beklersiniz?**

```csharp
public class GameManager : MonoBehaviour
{
    private async void Start()
    {
        // Sistem hazır değilse bekle
        await ResourceSystemBootstrap.Instance.WaitUntilReadyAsync();

        // Artık pool ve asset sistemleri kullanılabilir
        StartGame();
    }
}
```

**Alt sistemlere erişim:**

```csharp
var bootstrap = ResourceSystemBootstrap.Instance;

// Pool kullan
var bullet = bootstrap.Pools.Get<Bullet>();

// Asset yükle
var handle = await bootstrap.Tracker./* ... */;

// Bellek durumu
var sample = bootstrap.Monitor.TakeSample();
```

---

### `SceneResourceLoader`

**Dosya:** `Bootstrap/SceneResourceLoader.cs`

Sahne geçişlerini koordine eder. "Önceki sahneyi temizle → yeni asset'leri yükle → sahneyi aktive et" akışını yönetir.

```csharp
var sceneLoader = new SceneResourceLoader(bootstrap);

// Event'ler
sceneLoader.OnSceneLoadStarted    += name => ShowLoadingScreen();
sceneLoader.OnSceneLoadCompleted  += name => HideLoadingScreen();
sceneLoader.OnSceneLoadFailed     += (name, err) => ShowError(err);
sceneLoader.OnProgressUpdated     += progress =>
{
    loadingBar.fillAmount = progress.TotalProgress;
    loadingText.text      = progress.CurrentStep;
};

// Basit geçiş
await sceneLoader.LoadSceneAsync("GameLevel_02", level02Manifest);

// Seçeneklerle geçiş
await sceneLoader.LoadSceneAsync("GameLevel_02", level02Manifest,
    options: new SceneLoadOptions
    {
        WaitForPreload         = true,  // Asset yüklenene kadar sahneyi aktive etme
        MinLoadingScreenMs     = 1000,  // En az 1 saniye loading screen göster
        UnloadPreviousManifest = true,  // Önceki sahnenin asset'lerini temizle
        TrimPoolsOnTransition  = true,  // Geçişte havuzları trim et
    });
```

**Additive yükleme (çoklu sahne):**

```csharp
// UI sahnesi gibi sahneleri arka plana yükle
await sceneLoader.LoadAdditiveAsync("UIOverlay", uiManifest);

// Kaldır
await sceneLoader.UnloadAdditiveAsync("UIOverlay", uiManifest);
```

**`WaitForPreload = true` neden önemli?**

Unity normalde sahneyi yüklerken objeler aktive olur ama asset'ler henüz hazır olmayabilir. Sonuç: asset'ler yüklenmeden sahne görünür, oyuncu boş dünya görür. `WaitForPreload = true` sahneyi %90'da dondurur, asset preload bitince aktive eder.

---

## 8. Editor Araçları

Tüm editor araçları `#if UNITY_EDITOR` bloğunda. Build'e dahil olmaz.

---

### Pool Monitor (`PoolEditorWindow`)

**Açmak için:** `Window > ResourceSystem > Pool Monitor`

**Ne gösterir:**

```
┌─────────────────────────────────────────────────────────────────────┐
│ Ara: [___________] [Boşları Göster] [Auto Refresh]  [Trim] [Release]│
├──────────────────────────────────────────────────────────────────────┤
│ Pool: 6  |  Available: 145  |  InUse: 38  |  Toplam Spawn: 2847     │
├─────────────────┬───────────┬────────┬───────┬────────────┬─────────┤
│ Pool ID       ▲ │ Available │ In Use │ Total │    Fill    │ Spawned │
├─────────────────┼───────────┼────────┼───────┼────────────┼─────────┤
│ Pool<Bullet>    │    92     │   8    │  100  │ ████░░░░ 8%│  2450  │
│ Pool<VFXEffect> │    18     │   2    │   20  │ ██░░░░░░10%│   234  │
│ Pool<Goblin>    │     5     │  25    │   30  │ ████████83%│   163  │◄ Kırmızı!
└─────────────────┴───────────┴────────┴───────┴────────────┴─────────┘
```

**Kırmızı bar görürseniz:** O pool dolmak üzere. `maxSize`'ı artırın veya `expandStep`'i büyütün.

**Pool ID'ye tıklarsanız:** Alt kısımda detay paneli açılır. Expansions, InvalidCulled gibi metrikler görünür.

---

### Resource Manager (`ResourceManagerWindow`)

**Açmak için:** `Window > ResourceSystem > Resource Manager`

**4 sekme:**

**Assets:** Yüklü tüm asset'ler tablo halinde. Durum (Loaded/Loading/Failed), öncelik, boyut, ref sayısı görünür. Ref=0 olanlar "Unload" butonu gösterir.

**Memory:** Bellek bütçesi bar'ı, trend grafiği, baskı seviyesi. `Trim Memory` ve `Force GC` butonları.

**Profiler:** Frame bazlı pool ve RAM istatistikleri. CSV export butonu.

**Log:** Sistem eventlerinin zaman damgalı listesi.

---

### `PoolConfigDrawer` ve özel inspector'lar

Pool config struct'ı inspector'da foldout olarak görünür:

```
▼ Pool Config
   Initial Size:  [___10___]
   Max Size:      [__100___]
   ▓▓▓▓░░░░░░░░░ Initial / Max (10/100)   ← Görsel bar
   Auto Expand:   ✓
   Expand Step:   [____5___]
   ...
   ⓘ Her frame'de 5 obje oluşturulur. 10 obje için ~2 frame gerekir.
```

`AssetManifestSO` inspector'u üstte özet gösterir:

```
Toplam Entry: 12
Critical: 2 | High: 3 | Normal: 4 | Low: 2 | Preload: 1
⚠ 2 blocking entry var — yükleme başarısız olursa sahne durur.
```

---

## 9. Test Suite

**Dosya:** `Tests/PoolTests.cs` ve `Tests/ResourceManagerTests.cs`

NUnit + Unity Test Framework ile yazılmıştır.

**Çalıştırmak için:**
```
Window > General > Test Runner > PlayMode / EditMode
```

**PoolTests içindeki testler (25 adet):**

```
Constructor_NullPrefab_ThrowsArgumentNullException
Constructor_ValidPrefab_InitializesEmpty
PreloadAsync_FillsPool
PreloadAsync_CalledTwice_DoesNotDuplicate
Get_WithSyncFallback_ReturnsValidInstance
Get_CallsOnSpawn
Get_ActivesGameObject
Get_MultipleObjects_TracksAll
Get_BeyondMaxSize_ReturnsNull
Release_CallsOnDespawn
Release_DeactivatesGameObject
Release_MovesObjectToAvailable
Release_DuplicateRelease_LogsWarning
Release_ForeignObject_LogsWarning
GetHandle_DisposeCausesRelease
GetHandle_NullValue_ImplicitBoolFalse
ReleaseAll_ReleasesEveryInUseObject
TrimTo_ReducesAvailablePool
TrimTo_RespectsMinRetainSize
GetStats_ReflectsCurrentState
Dispose_PreventsSubsequentGet
Dispose_CanBeCalledMultipleTimes
Get_CullsInvalidObjectsFromQueue
```

**ResourceManagerTests içindekiler:**

```
AssetHandleTrackerTests (9 test)
UnloadSchedulerTests (5 test)
MemorySnapshotTests (3 test)
WarmupStrategyTests (2 test)
```

**Test yazarken dikkat:** `FakeAddressablesLoader` gibi test double'lar kullanılıyor. Gerçek Addressables çağrısı olmadan test yapılabiliyor.

---

## 10. Kurulum Rehberi

### Adım 1: Paket bağımlılıkları

`Packages/manifest.json`'a Addressables eklenmiş olmalı:

```json
{
  "dependencies": {
    "com.unity.addressables": "1.21.0",
    "com.unity.nuget.newtonsoft-json": "3.0.2"
  }
}
```

### Adım 2: Dosyaları projeye kopyalayın

```
Assets/
└── ResourceSystem/
    ├── Core/
    ├── Memory/
    ├── Addressables/
    ├── Diagnostics/
    ├── Bootstrap/
    ├── Editor/      ← Editor klasörü içinde olması önemli değil, #if UNITY_EDITOR ile korumalı
    └── Tests/
```

### Adım 3: Assembly Definition oluşturun (büyük projeler için)

`ResourceSystem.asmdef`:
```json
{
  "name": "ResourceSystem",
  "references": [
    "Unity.Addressables",
    "Unity.ResourceManager"
  ],
  "includePlatforms": [],
  "excludePlatforms": []
}
```

`ResourceSystem.Editor.asmdef`:
```json
{
  "name": "ResourceSystem.Editor",
  "references": ["ResourceSystem"],
  "includePlatforms": ["Editor"]
}
```

`ResourceSystem.Tests.asmdef`:
```json
{
  "name": "ResourceSystem.Tests",
  "references": ["ResourceSystem", "UnityEngine.TestRunner", "UnityEditor.TestRunner"],
  "includePlatforms": ["Editor"]
}
```

### Adım 4: ScriptableObject'leri oluşturun

```
Assets/Configs/
├── MemoryBudget.asset          Create > ResourceSystem > Memory Budget
├── PoolConfig_Bullet.asset     Create > ResourceSystem > Pool Config
├── PoolConfig_VFX.asset
└── Manifests/
    ├── Manifest_MainMenu.asset  Create > ResourceSystem > Asset Manifest
    └── Manifest_Level01.asset
```

### Adım 5: Bootstrap kurulum

1. Hierarchy'de `[ResourceSystem]` adlı boş GameObject oluşturun
2. `ResourceSystemBootstrap` bileşenini ekleyin
3. Inspector'da `Memory Budget` ve `Initial Manifest` alanlarını doldurun
4. `Don't Destroy On Load: true` yapın
5. Play'e basın — Console'da başlatma logları görünmeli

### Adım 6: İlk pool'unuzu kurun

```csharp
public class BulletManager : MonoBehaviour
{
    [SerializeField] private Bullet        bulletPrefab;
    [SerializeField] private PoolConfigSO  poolConfig;

    private GenericObjectPool<Bullet> _pool;

    private async void Awake()
    {
        // Bootstrap hazır olana kadar bekle
        await ResourceSystemBootstrap.Instance.WaitUntilReadyAsync();

        // Pool oluştur
        _pool = new GenericObjectPool<Bullet>(
            bulletPrefab,
            transform,
            PoolConfig.FromSO(poolConfig),
            "BulletPool"
        );

        // Preload
        await _pool.PreloadAsync();
    }

    public void Fire(Vector3 pos, Quaternion rot)
    {
        var bullet = _pool.Get();
        if (bullet == null) return;
        bullet.transform.SetPositionAndRotation(pos, rot);
    }

    private void OnDestroy() => _pool?.Dispose();
}
```

---

## 11. Sık Kullanım Örnekleri

### Örnek A: Bullet Hell (saniyede 300+ mermi)

```csharp
// Mermi her 0.016 saniyede bir ateşleniyor
// Pool olmadan: 60/sn * 300 merge = 18.000 Instantiate/sn → GC krizi
// Pool ile: 0 Instantiate (hepsi hazır)

public class BulletHellShooter : MonoBehaviour
{
    private GenericObjectPool<Bullet> _pool;

    private async void Awake()
    {
        _pool = new GenericObjectPool<Bullet>(prefab, transform,
            new PoolConfig { initialSize = 500, maxSize = 1000, autoExpand = true });
        await _pool.PreloadAsync();
    }

    // Her frame çağrılıyor
    private void Update()
    {
        if (!shooting) return;

        // Get() bu kadar hızlı → profiler'da görünmez bile
        var bullet = _pool.Get();
        if (bullet == null) return;

        bullet.transform.SetPositionAndRotation(firePoint.position, firePoint.rotation);
    }

    // Bullet.cs içinde:
    // private void OnCollisionEnter(Collision c) => _pool.Release(this);
    // private void OnBecameInvisible()            => _pool.Release(this);
}
```

### Örnek B: Open World Zone Streaming

```csharp
public class WorldManager : MonoBehaviour
{
    [SerializeField] private AssetManifestSO[] zonManifests; // Her zone için bir manifest
    private SceneResourceLoader _sceneLoader;
    private int _currentZone = -1;

    private void Awake()
    {
        _sceneLoader = new SceneResourceLoader(ResourceSystemBootstrap.Instance);
        _sceneLoader.OnProgressUpdated += p => loadingUI.SetProgress(p.TotalProgress);
    }

    public async void EnterZone(int zoneIndex)
    {
        if (zoneIndex == _currentZone) return;

        // Geçiş
        await _sceneLoader.LoadSceneAsync(
            $"Zone_{zoneIndex:D2}",
            zonManifests[zoneIndex],
            options: new SceneLoadOptions { MinLoadingScreenMs = 800 });

        _currentZone = zoneIndex;
    }
}
```

### Örnek C: UI Liste Recycling (1000 item)

```csharp
// InventoryUI: 1000 item'ı listele
// Her Refresh'te hepsini Destroy/Instantiate yapmak:  ~50ms spike
// Pool ile: ~0.5ms

public class InventoryUI : MonoBehaviour
{
    private GenericObjectPool<InventorySlot> _slotPool;
    private readonly List<InventorySlot>     _active = new();

    private async void Awake()
    {
        _slotPool = new GenericObjectPool<InventorySlot>(slotPrefab, content,
            new PoolConfig { initialSize = 50, maxSize = 200 });
        await _slotPool.PreloadAsync();
    }

    public void Refresh(IList<Item> items)
    {
        // Tüm aktif slot'ları havuza geri ver
        foreach (var slot in _active) _slotPool.Release(slot);
        _active.Clear();

        // Sadece görünür item sayısı kadar al
        foreach (var item in items)
        {
            var slot = _slotPool.Get();
            if (slot == null) break;
            slot.Bind(item);
            _active.Add(slot);
        }
    }
}
```

### Örnek D: Context-aware enemy spawn

```csharp
// EnemySpawnContext ile spawn edilen düşman kendi durumunu hemen biliyor
public struct EnemySpawnContext
{
    public int   Level;
    public float DifficultyMultiplier;
    public Transform Target;
}

public class Goblin : MonoBehaviour, IPoolableWithContext<EnemySpawnContext>
{
    private int   _level;
    private float _hp;

    public bool IsValid => this != null;
    public void OnSpawn() { _level = 1; _hp = 100; }

    public void OnSpawn(EnemySpawnContext ctx)
    {
        _level = ctx.Level;
        _hp    = 100 * ctx.Level * ctx.DifficultyMultiplier;
        GetComponent<AIBrain>().SetTarget(ctx.Target);
    }

    public void OnDespawn()
    {
        GetComponent<AIBrain>().ClearTarget();
    }
}

// Kullanım:
var goblin = pool.Get(new EnemySpawnContext
{
    Level                = 5,
    DifficultyMultiplier = 1.5f,
    Target               = player.transform
});
```

---

## 12. Sık Yapılan Hatalar

### ❌ Hata 1: OnDespawn içinde Destroy çağırmak

```csharp
// YANLIŞ
public void OnDespawn()
{
    Destroy(gameObject); // ← Bunu yapma! Pool zaten yönetiyor
}

// DOĞRU
public void OnDespawn()
{
    _rb.velocity = Vector3.zero; // Sadece state sıfırla
    StopAllCoroutines();
}
```

### ❌ Hata 2: Pool'u Dispose etmeden sahneyi yüklemek

```csharp
// YANLIŞ — pool GC'ye terk ediliyor, objeleri leak oluyor
private void OnDestroy()
{
    // Hiçbir şey yapmıyor
}

// DOĞRU
private void OnDestroy()
{
    _pool?.Dispose(); // Her zaman
    _registry?.Dispose();
}
```

### ❌ Hata 3: Pool'dan alınan objeyi Release etmeden sahneden çıkmak

```csharp
// YANLIŞ — obje kullanımda kalıyor, bir sonraki sahnede InUseCount hatalı
private async void LoadNextLevel()
{
    await sceneManager.LoadSceneAsync("Level2");
}

// DOĞRU
private async void LoadNextLevel()
{
    _pool.ReleaseAll(); // Önce temizle
    await sceneManager.LoadSceneAsync("Level2");
}
```

### ❌ Hata 4: maxSize = 0 (sınırsız) bırakmak

```csharp
// YANLIŞ — bellek açık büfe
var config = new PoolConfig { initialSize = 10, maxSize = 0 }; // Sınırsız

// DOĞRU — her zaman makul bir limit
var config = new PoolConfig { initialSize = 10, maxSize = 100 };
```

### ❌ Hata 5: Update() içinde TrimIdle() çağırmak

```csharp
// YANLIŞ — TrimIdle O(n) işlem, her frame çok pahalı
private void Update()
{
    _pool.TrimIdle(); // Her frame çalışıyor!
}

// DOĞRU — InvokeRepeating veya Coroutine ile aralıklı çalıştır
private void Start()
{
    InvokeRepeating(nameof(PeriodicTrim), 30f, 30f); // 30'da bir
}
private void PeriodicTrim() => _pool.TrimIdle();
```

### ❌ Hata 6: Aynı objeyi iki kez Release etmek

```csharp
// YANLIŞ — Release → Release → hata logu
pool.Release(bullet);
pool.Release(bullet); // "bu havuza ait değil" uyarısı

// DOĞRU — null kontrolü veya state flag
public class Bullet : MonoBehaviour, IPoolable
{
    private bool _released;

    public void ReturnToPool()
    {
        if (_released) return;
        _released = true;
        BulletPool.Instance.Release(this);
    }

    public void OnSpawn()   => _released = false;
    public void OnDespawn() { }
}
```

### ❌ Hata 7: PoolHandle'ı saklamak

```csharp
// YANLIŞ — handle using dışında tutulursa ne zaman dispose edilecek belli değil
private PoolHandle<Bullet> _savedHandle; // ← Tehlikeli

private void Fire()
{
    _savedHandle = pool.GetHandle(); // Blok yok, Dispose çağrılmayacak
}

// DOĞRU — uzun ömürlü objeler için doğrudan Get() kullanın
private Bullet _activeBullet;

private void Fire() => _activeBullet = pool.Get();
private void Hit()  => pool.Release(_activeBullet);
```

---

## 13. Performans Notları

### Pool boyutu nasıl belirlenir?

1. Oyununuzu oynayın
2. `PoolDiagnostics.LogAll()` çağırın
3. `FillRatio > 0.9` olan pool'ların `maxSize`'ını artırın
4. `TotalSpawned == 0` olan pool'ların `initialSize`'ını azaltın

### Preload ne kadar sürmeli?

Yükleme ekranı için 2-3 saniye makul. Eğer daha uzun sürüyorsa:
- `preloadBatchPerFrame` değerini artırın
- `WarmupMode.PriorityOrdered` kullanın (critical önce, gerisini async)
- initialSize değerlerini gözden geçirin

### Bellek bütçesini nasıl ayarlarsınız?

```
Hedef platform RAM / 4 = makul asset bütçesi

Örnek:
- iPhone 12 (4 GB RAM): 4096 / 4 = 1024 MB bütçe ← çok cömert
- Gerçekçi: toplam RAM'in %15-20'si
- iPhone 12 için: 600-800 MB makul
```

### GC spike'ları için kontrol listesi

```
✓ TrimIdle() Update() içinde çağrılmıyor mu?
✓ Release() hep çağrılıyor mu? (memory leak yok mu?)
✓ Pool'ların maxSize'ı makul mu? (sınırsız bırakılmamış)
✓ OnDespawn içinde Destroy çağrılmıyor mu?
✓ PoolHandle kullanılan yerlerde using var kullanılıyor mu?
✓ ResourceProfiler'da spawn pattern anormal değil mi?
```

---

*Dokümantasyon sonu.*

---

> **Versiyon:** 1.0  
> **Script sayısı:** 25  
> **Toplam satır:** ~6.400  
> **Katmanlar:** Core · Memory · Addressables · Diagnostics · Bootstrap · Editor · Tests
