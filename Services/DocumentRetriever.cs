using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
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
        public long EmbeddingMs { get; init; }
        public long VectorSearchMs { get; init; }
    }

    public class DocumentRetriever
    {
        private static List<CachedChunk>? _cache;
        private static string _cacheModel = string.Empty;
        private static DateTime _cacheTime = DateTime.MinValue;
        private static readonly SemaphoreSlim Lock = new(1, 1);
        private static readonly ConcurrentDictionary<string, (DateTime ExpiresAt, RetrievalResult Result)> _queryCache = new();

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

        public static void Invalidate()
        {
            _cache = null;
            _queryCache.Clear();
        }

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

        private static string NormalizeText(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return string.Empty;
            string decomposed = input.Trim().Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (char c in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(c == 'đ' ? 'd' : (c == 'Đ' ? 'D' : c));
                }
            }
            return sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
        }

        public async Task<RetrievalResult> SearchAsync(string question, CancellationToken ct, bool debug = false)
        {
            string normKey = $"{_opt.EmbeddingModel}:{NormalizeText(question)}";
            if (!debug && _queryCache.TryGetValue(normKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
            {
                _log.LogInformation("RAG cache hit cho '{Question}' (EmbeddingMs=0, VectorSearchMs=0)", question);
                return cached.Result;
            }

            var all = await LoadAsync(ct);
            if (all.Count == 0) return new RetrievalResult();

            var embSw = Stopwatch.StartNew();
            float[] q = await _embed.EmbedOneAsync(question, ct);
            embSw.Stop();

            var vecSw = Stopwatch.StartNew();
            var qTokens = NormalizeText(question)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(t => t.Length >= 3)
                .Distinct()
                .ToList();

            var scored = all
                .Where(c => c.Vector.Length == q.Length)
                .Select(c =>
                {
                    float baseScore = VectorHelper.Dot(q, c.Vector);
                    string normTitle = NormalizeText(c.SourceTitle);
                    bool titleHit = qTokens.Count > 0 && qTokens.Any(t => normTitle.Contains(t));
                    float score = titleHit ? Math.Min(1.0f, baseScore + 0.06f) : baseScore;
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
            vecSw.Stop();

            _log.LogInformation(
                "RAG: câu hỏi '{Question}', điểm cao nhất {Best:F3}, giữ {Count} đoạn (EmbeddingMs={EmbMs}, VectorSearchMs={VecMs})",
                question, scored.Count == 0 ? 0 : scored[0].Score, hits.Count, embSw.ElapsedMilliseconds, vecSw.ElapsedMilliseconds);

            var result = new RetrievalResult
            {
                Hits = hits,
                EmbeddingMs = embSw.ElapsedMilliseconds,
                VectorSearchMs = vecSw.ElapsedMilliseconds
            };

            if (!debug && _queryCache.Count < 200)
            {
                _queryCache[normKey] = (DateTime.UtcNow.AddMinutes(2), result);
            }

            return result;
        }
    }
}
