using System;
using System.Threading;
using System.Threading.Tasks;

namespace ResourceSystem.Core
{
    /// <summary>
    /// Tip-agnostik havuz yönetim arayüzü.
    /// Reflection kullanmadan toplu işlemler (preload, trim, release)
    /// ve istatistik sorguları yapılmasına olanak tanır.
    /// </summary>
    public interface IPool : IDisposable
    {
        /// <summary>Havuzun benzersiz kimliği.</summary>
        string PoolId { get; }

        /// <summary>Havuzlanan component'in Type bilgisi.</summary>
        Type ElementType { get; }

        /// <summary>Kullanıma hazır bekleyen obje sayısı.</summary>
        int AvailableCount { get; }

        /// <summary>Aktif kullanımda olan obje sayısı.</summary>
        int InUseCount { get; }

        /// <summary>Havuzdaki toplam obje sayısı (Available + InUse).</summary>
        int TotalCount { get; }

        /// <summary>Preload işleminin tamamlanıp tamamlanmadığı.</summary>
        bool PreloadComplete { get; }

        /// <summary>Havuzun dispose edilip edilmediği.</summary>
        bool IsDisposed { get; }

        /// <summary>Havuz istatistik anlık görüntüsü.</summary>
        PoolStats GetStats();

        /// <summary>Tüm başlangıç objelerini async olarak oluşturur.</summary>
        Task PreloadAsync(IProgress<float> progress = null, CancellationToken ct = default);

        /// <summary>Kullanımdaki tüm objeleri havuza iade eder.</summary>
        void ReleaseAll();

        /// <summary>Havuzu belirtilen boyuta indirir.</summary>
        int TrimTo(int targetSize);

        /// <summary>Idle süresi dolmuş objeleri temizler.</summary>
        int TrimIdle();

        /// <summary>Havuzdaki tüm boş objeleri temizler.</summary>
        void Clear();
    }
}
