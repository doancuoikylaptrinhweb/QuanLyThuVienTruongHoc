using LibraryManagement.Helpers;
using LibraryManagement.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LibraryManagement.Services
{
    public class CachedChunk
    {
        public long ChunkID { get; init; }
        public string SourceType { get; init; } = string.Empty;
        public long SourceID { get; init; }
        public string SourceTitle { get; init; } = string.Empty;
        public string SourceUrl { get; init; } = string.Empty;
        public int ChunkIndex { get; init; }
        public string Content { get; init; } = string.Empty;
        public float[] Vector { get; init; } = Array.Empty<float>();
    }

    public class RetrievedChunk
    {
        public CachedChunk Chunk { get; init; } = null!;
        public float Score { get; init; }
        public bool PassedThreshold { get; init; }
    }

    public class RetrievalResult
    {
        public List<RetrievedChunk> Hits { get; init; } = new();
        public bool HasRelevant => Hits.Any(h => h.PassedThreshold);
    }

    public class DocumentRetriever
    {
        private static List<CachedChunk>? _cache;
        private static string _cacheModel = string.Empty;
        private static DateTime _cacheTime = DateTime.MinValue;
        private static readonly SemaphoreSlim Lock = new(1, 1);

        private readonly DataContext _db;
        private readonly EmbeddingClient _embed;
        private readonly RagOptions _opt;
        private readonly ILogger<DocumentRetriever> _log;

        public DocumentRetriever(
            DataContext db,
            EmbeddingClient embed,
            IOptions<RagOptions> options,
            ILogger<DocumentRetriever> log)
        {
            _db = db;
            _embed = embed;
            _opt = options.Value;
            _log = log;
        }

        public static void Invalidate() => _cache = null;

        private bool CacheValid() =>
            _cache != null && _cacheModel == _opt.EmbeddingModel
            && DateTime.UtcNow - _cacheTime < TimeSpan.FromMinutes(5);

        private async Task<List<CachedChunk>> LoadAsync(CancellationToken ct)
        {
            if (CacheValid()) return _cache!;

            await Lock.WaitAsync(ct);
            try
            {
                if (CacheValid()) return _cache!;

                var rows = await _db.KnowledgeChunks
                    .AsNoTracking()
                    .Where(c => c.EmbeddingModel == _opt.EmbeddingModel)
                    .Select(c => new
                    {
                        c.ChunkID,
                        c.SourceType,
                        c.SourceID,
                        c.SourceTitle,
                        c.SourceUrl,
                        c.ChunkIndex,
                        c.Content,
                        c.Embedding
                    })
                    .ToListAsync(ct);

                _cache = rows.Select(r => new CachedChunk
                {
                    ChunkID = r.ChunkID,
                    SourceType = r.SourceType,
                    SourceID = r.SourceID,
                    SourceTitle = r.SourceTitle,
                    SourceUrl = r.SourceUrl,
                    ChunkIndex = r.ChunkIndex,
                    Content = r.Content,
                    Vector = VectorHelper.ToFloats(r.Embedding)
                }).ToList();

                _cacheModel = _opt.EmbeddingModel;
                _cacheTime = DateTime.UtcNow;
                return _cache;
            }
            finally
            {
                Lock.Release();
            }
        }

        public async Task<RetrievalResult> SearchAsync(string question, CancellationToken ct, bool debug = false)
        {
            var all = await LoadAsync(ct);
            if (all.Count == 0) return new RetrievalResult();

            float[] q = await _embed.EmbedOneAsync(question, ct);

            var scored = all
                .Where(c => c.Vector.Length == q.Length)
                .Select(c =>
                {
                    float score = VectorHelper.Dot(q, c.Vector);
                    return new RetrievedChunk
                    {
                        Chunk = c,
                        Score = score,
                        PassedThreshold = score >= _opt.MinScore
                    };
                })
                .OrderByDescending(r => r.Score)
                .ToList();

            var hits = scored.Where(r => debug || r.PassedThreshold).Take(_opt.TopK).ToList();

            _log.LogInformation("RAG: câu hỏi '{Question}', điểm cao nhất {Best:F3}, giữ {Count} đoạn",
                question, scored.Count == 0 ? 0 : scored[0].Score, hits.Count);

            return new RetrievalResult { Hits = hits };
        }
    }
}
