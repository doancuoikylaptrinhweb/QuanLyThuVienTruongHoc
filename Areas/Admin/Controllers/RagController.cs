using LibraryManagement.Models;
using LibraryManagement.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LibraryManagement.Areas.Admin.Controllers
{
    [Area("Admin")]
    [Authorize(Roles = "Admin,Librarian")]
    public class RagController : AdminBaseController
    {
        private readonly DataContext _db;
        private readonly DocumentIndexer _indexer;
        private readonly DocumentRetriever _retriever;

        public RagController(DataContext db, DocumentIndexer indexer, DocumentRetriever retriever)
        {
            _db = db;
            _indexer = indexer;
            _retriever = retriever;
        }

        [HttpGet]
        [Route("Admin/Rag")]
        [Route("Admin/Rag/Index")]
        public async Task<IActionResult> Index()
        {
            ViewBag.ActiveBooks = await _db.Books.CountAsync(b => b.IsActive == true);
            ViewBag.IndexedDocs = await _db.KnowledgeChunks
                .Select(c => c.SourceType + ":" + c.SourceID)
                .Distinct()
                .CountAsync();
            ViewBag.Chunks = await _db.KnowledgeChunks.CountAsync();
            ViewBag.Models = await _db.KnowledgeChunks
                .Select(c => c.EmbeddingModel)
                .Distinct()
                .ToListAsync();

            return View();
        }

        [HttpPost("Admin/Rag/Reindex")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Reindex(bool force, CancellationToken ct)
        {
            var r = await _indexer.IndexAllAsync(force, ct);
            string message = $"Đã lập chỉ mục {r.DocumentsIndexed} tài liệu ({r.ChunksCreated} đoạn), " +
                             $"bỏ qua {r.DocumentsSkipped} tài liệu không đổi, xóa chỉ mục của {r.DocumentsRemoved} tài liệu không còn hiệu lực.";
            if (r.Errors.Count > 0)
            {
                message += " LỖI: " + string.Join("; ", r.Errors.Take(3));
            }
            TempData["Message"] = message;
            return RedirectToAction(nameof(Index));
        }

        [HttpGet("Admin/Rag/Test")]
        public IActionResult Test() => View(new RetrievalResult());

        [HttpPost("Admin/Rag/Test")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Test(string question, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(question)) return View(new RetrievalResult());

            ViewBag.Question = question.Trim();
            try
            {
                return View(await _retriever.SearchAsync(question.Trim(), ct, debug: true));
            }
            catch (Exception ex)
            {
                ViewBag.Error = ex.Message;
                return View(new RetrievalResult());
            }
        }
    }
}
