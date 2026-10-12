using UnityEngine;

namespace ResourceSystem.Core
{
    /// <summary>
    /// Pool yönetimi altındaki her objenin yaşam döngüsünü (OnSpawn / OnDespawn / IsValid) yöneten temel sözleşme.
    /// GenericObjectPool{T} Unity Component (GameObject) türleri ile çalışır.
    /// </summary>
    public interface IPoolable
    {
        /// <summary>
        /// Havuzdan çıkarılıp aktif kullanıma verildiğinde çağrılır.
        /// State sıfırlama, component aktivasyonu bu aşamada yapılır.
        /// </summary>
        void OnSpawn();

        /// <summary>
        /// Kullanım bittikten sonra havuza geri iade edildiğinde çağrılır.
        /// Event unsub, coroutine durdurma, veri temizleme bu aşamada yapılır.
        /// </summary>
        void OnDespawn();

        /// <summary>
        /// Objenin hâlâ geçerli ve kullanılabilir olup olmadığını döner.
        /// False döndüğünde havuz bu objeyi destroy eder ve yenisiyle değiştirir.
        /// </summary>
        bool IsValid { get; }
    }

    /// <summary>
    /// Pool'dan alınan objenin sahip bileşenine (owner) erişmesini sağlar.
    /// İsteğe bağlı; yalnızca parent pool referansına ihtiyaç duyan objeler implemente eder.
    /// </summary>
    public interface IPoolOwned
    {
        /// <summary>Bu objeye sahip olan pool'un ID'si.</summary>
        string OwnerPoolId { get; set; }
    }

    /// <summary>
    /// Havuzdan çıkarılırken tip-güvenli context verisi alabilen objeler için genişletilmiş arayüz.
    /// </summary>
    public interface IPoolableWithContext<TContext> : IPoolable
    {
        /// <summary>
        /// OnSpawn'ın context-aware versiyonu.
        /// Spawn anında ek veri (pozisyon, hasar, hedef vb.) iletmek için kullanılır.
        /// </summary>
        void OnSpawn(TContext context);
    }
}
