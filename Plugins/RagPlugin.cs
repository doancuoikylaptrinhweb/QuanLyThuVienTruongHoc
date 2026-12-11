using System.ComponentModel;
using System.Text;
using LibraryManagement.Models;
using LibraryManagement.Services;
using Microsoft.SemanticKernel;

namespace LibraryManagement.Plugins
{
    public class RagPlugin
    {
        private readonly DocumentRetriever _retriever;
        private readonly ILogger<RagPlugin> _log;

        public List<SourceDto> CollectedSources { get; } = new();

        public RagPlugin(DocumentRetriever retriever, ILogger<RagPlugin> log)
        {
            _retriever = retriever;
            _log = log;
        }

        [KernelFunction("search_knowledge_base")]
        [Description("Tìm kiếm thông tin văn bản bằng ngữ nghĩa (RAG) trong nội dung giới thiệu sách, tiểu sử tác giả, nội quy thư viện và tài liệu hướng dẫn sử dụng website.")]
        public async Task<string> SearchKnowledgeBaseAsync(
            [Description("Câu truy vấn đầy đủ ý nghĩa (nếu người dùng hỏi nối tiếp, hãy tự bổ sung chủ ngữ/ngữ cảnh từ lượt trước).")] string query,
            CancellationToken ct = default)
        {
            _log.LogInformation("Tool Rag.search_knowledge_base: query='{Query}'", query);

            var retrieval = await _retriever.SearchAsync(query, ct);
            if (!retrieval.HasRelevant)
                return "Không tìm thấy đoạn văn bản nào đủ liên quan trong kho tri thức RAG của thư viện.";

            var groups = retrieval.Hits
                .GroupBy(h => new { h.Chunk.SourceType, h.Chunk.SourceID, h.Chunk.SourceTitle, h.Chunk.SourceUrl })
                .Select(g => new
                {
                    g.Key.SourceType,
                    g.Key.SourceID,
                    g.Key.SourceTitle,
                    g.Key.SourceUrl,
                    Best = g.Max(x => x.Score),
                    Chunks = g.OrderBy(x => x.Chunk.ChunkIndex).Select(x => x.Chunk.Content).ToList()
                })
                .OrderByDescending(g => g.Best)
                .ToList();

            var sb = new StringBuilder();
            foreach (var g in groups)
            {
                var existing = CollectedSources.FirstOrDefault(s =>
                    s.SourceType == g.SourceType && s.SourceID == g.SourceID);

                string label;
                if (existing == null)
                {
                    label = $"Nguồn {CollectedSources.Count + 1}";
                    CollectedSources.Add(new SourceDto
                    {
                        Label = label,
                        SourceType = g.SourceType,
                        SourceID = g.SourceID,
                        Title = g.SourceTitle,
                        Url = g.SourceUrl
                    });
                }
                else
                {
                    label = existing.Label;
                }

                sb.AppendLine($"[{label}] Tiêu đề: {g.SourceTitle}");
                foreach (var c in g.Chunks)
                {
                    sb.AppendLine(c);
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }
    }
}
