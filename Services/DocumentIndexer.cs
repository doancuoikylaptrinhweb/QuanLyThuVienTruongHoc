using System.Security.Cryptography;
using System.Text;
using LibraryManagement.Helpers;
using LibraryManagement.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace LibraryManagement.Services
{
    public class IndexResult
    {
        public int DocumentsIndexed { get; set; }
        public int DocumentsSkipped { get; set; }
        public int DocumentsRemoved { get; set; }
        public int ChunksCreated { get; set; }
        public List<string> Errors { get; } = new();
    }

    public class DocumentIndexer
    {
        private readonly DataContext _db;
        private readonly EmbeddingClient _embed;
        private readonly RagOptions _opt;

        public DocumentIndexer(DataContext db, EmbeddingClient embed, IOptions<RagOptions> options)
        {
            _db = db;
            _embed = embed;
            _opt = options.Value;
        }

        private sealed record IndexDoc(string SourceType, long SourceID, string Title, string Url, string RawText);

        public async Task<IndexResult> IndexAllAsync(bool force, CancellationToken ct = default)
        {
            var result = new IndexResult();
            var docs = new List<IndexDoc>();

            // 1. Sách đang lưu hành
            var categories = await _db.Categories.AsNoTracking()
                .ToDictionaryAsync(c => c.CategoryID, c => c.CategoryName ?? string.Empty, ct);
            var authors = await _db.Authors.AsNoTracking()
                .ToDictionaryAsync(a => a.AuthorID, a => a.AuthorName ?? string.Empty, ct);

            var books = await _db.Books.AsNoTracking()
                .Where(b => b.IsActive == true)
                .Select(b => new { b.BookID, b.BookCode, b.Title, b.CategoryID, b.AuthorID, b.PublishYear, b.Summary, b.Contents })
                .ToListAsync(ct);

            foreach (var b in books)
            {
                string title = string.IsNullOrWhiteSpace(b.Title) ? $"Sách #{b.BookID}" : b.Title.Trim();
                string code = !string.IsNullOrWhiteSpace(b.BookCode) ? b.BookCode : $"MS{b.BookID:D4}";
                string catName = categories.TryGetValue(b.CategoryID, out var cn) ? cn : string.Empty;
                string authName = authors.TryGetValue(b.AuthorID, out var an) ? an : string.Empty;
                string cleanSummary = TextChunker.CleanHtml(b.Summary);
                string cleanBody = TextChunker.CleanHtml(b.Contents);

                string fullText = string.Join("\n", new[]
                {
                    $"Mã sách: {code}. Thể loại: {catName}. Tác giả: {authName}. Năm xuất bản: {b.PublishYear}.",
                    cleanSummary,
                    cleanBody
                }.Where(s => !string.IsNullOrWhiteSpace(s)));

                docs.Add(new IndexDoc("Book", b.BookID, title, $"/Book/Detail/{b.BookID}", fullText));
            }

            // 2. Thể loại sách
            var catDocs = await _db.Categories.AsNoTracking()
                .Where(c => c.IsActive)
                .Select(c => new { c.CategoryID, c.CategoryName, c.Description })
                .ToListAsync(ct);

            foreach (var c in catDocs)
            {
                string catTitle = string.IsNullOrWhiteSpace(c.CategoryName) ? $"Thể loại #{c.CategoryID}" : c.CategoryName.Trim();
                string catDesc = TextChunker.CleanHtml(c.Description);
                string text = string.IsNullOrWhiteSpace(catDesc)
                    ? $"Thể loại sách trong thư viện: {catTitle}."
                    : $"Thể loại: {catTitle}. Mô tả: {catDesc}";
                docs.Add(new IndexDoc("Category", c.CategoryID, $"Thể loại: {catTitle}", $"/Lookup?categoryId={c.CategoryID}", text));
            }

            // 3. Tác giả có tiểu sử
            var authorDocs = await _db.Authors.AsNoTracking()
                .Where(a => a.IsActive != false && a.Bio != null && a.Bio != "")
                .Select(a => new { a.AuthorID, a.AuthorName, a.Bio })
                .ToListAsync(ct);

            foreach (var a in authorDocs)
            {
                string name = string.IsNullOrWhiteSpace(a.AuthorName) ? $"Tác giả #{a.AuthorID}" : a.AuthorName.Trim();
                string bio = TextChunker.CleanHtml(a.Bio);
                if (!string.IsNullOrWhiteSpace(bio))
                {
                    docs.Add(new IndexDoc("Author", a.AuthorID, $"Tác giả: {name}", $"/Lookup?keyword={Uri.EscapeDataString(name)}", bio));
                }
            }

            // 3. Tài liệu nội quy & hướng dẫn sử dụng thư viện
            docs.AddRange(GetBuiltInLibraryGuides());

            // Xóa các chunk của tài liệu không còn tồn tại / đã ngừng lưu hành
            var activeKeys = docs.Select(d => $"{d.SourceType}:{d.SourceID}").ToHashSet();
            var existingChunks = await _db.KnowledgeChunks.ToListAsync(ct);
            var stale = existingChunks.Where(c => !activeKeys.Contains($"{c.SourceType}:{c.SourceID}")).ToList();
            if (stale.Count > 0)
            {
                result.DocumentsRemoved = stale.Select(c => $"{c.SourceType}:{c.SourceID}").Distinct().Count();
                _db.KnowledgeChunks.RemoveRange(stale);
                await _db.SaveChangesAsync(ct);
            }

            foreach (var doc in docs)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await IndexOneAsync(doc, force, result, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result.Errors.Add($"{doc.SourceType} #{doc.SourceID} ({doc.Title}): {ex.Message}");
                    _db.ChangeTracker.Clear();
                }
            }

            DocumentRetriever.Invalidate();
            return result;
        }

        public async Task SyncBookAsync(long bookId, CancellationToken ct = default)
        {
            var b = await _db.Books.AsNoTracking().FirstOrDefaultAsync(x => x.BookID == bookId, ct);
            if (b == null || b.IsActive != true)
            {
                await RemoveBookAsync(bookId, ct);
                return;
            }

            var catName = await _db.Categories.AsNoTracking()
                .Where(c => c.CategoryID == b.CategoryID)
                .Select(c => c.CategoryName)
                .FirstOrDefaultAsync(ct) ?? string.Empty;
            var authName = await _db.Authors.AsNoTracking()
                .Where(a => a.AuthorID == b.AuthorID)
                .Select(a => a.AuthorName)
                .FirstOrDefaultAsync(ct) ?? string.Empty;

            string title = string.IsNullOrWhiteSpace(b.Title) ? $"Sách #{b.BookID}" : b.Title.Trim();
            string code = !string.IsNullOrWhiteSpace(b.BookCode) ? b.BookCode : $"MS{b.BookID:D4}";
            string fullText = string.Join("\n", new[]
            {
                $"Mã sách: {code}. Thể loại: {catName}. Tác giả: {authName}. Năm xuất bản: {b.PublishYear}.",
                TextChunker.CleanHtml(b.Summary),
                TextChunker.CleanHtml(b.Contents)
            }.Where(s => !string.IsNullOrWhiteSpace(s)));

            var doc = new IndexDoc("Book", b.BookID, title, $"/Book/Detail/{b.BookID}", fullText);
            await IndexOneAsync(doc, force: false, new IndexResult(), ct);
            DocumentRetriever.Invalidate();
        }

        public async Task RemoveBookAsync(long bookId, CancellationToken ct = default)
        {
            var old = await _db.KnowledgeChunks
                .Where(c => c.SourceType == "Book" && c.SourceID == bookId)
                .ToListAsync(ct);
            if (old.Count > 0)
            {
                _db.KnowledgeChunks.RemoveRange(old);
                await _db.SaveChangesAsync(ct);
            }
            DocumentRetriever.Invalidate();
        }

        private async Task IndexOneAsync(IndexDoc doc, bool force, IndexResult result, CancellationToken ct)
        {
            string hash = Hash($"{doc.Title}|{doc.Url}|{doc.RawText}|{_opt.ChunkSize}|{_opt.ChunkOverlap}");

            bool upToDate = !force && await _db.KnowledgeChunks.AnyAsync(c =>
                c.SourceType == doc.SourceType &&
                c.SourceID == doc.SourceID &&
                c.ContentHash == hash &&
                c.EmbeddingModel == _opt.EmbeddingModel, ct);

            if (upToDate)
            {
                result.DocumentsSkipped++;
                return;
            }

            var pieces = TextChunker.Split(doc.RawText, _opt.ChunkSize, _opt.ChunkOverlap);

            // Gọi Embedding API TRƯỚC khi sửa DB để tránh mất dữ liệu cũ nếu dịch vụ lỗi
            var vectors = pieces.Count == 0
                ? new List<float[]>()
                : await _embed.EmbedAsync(pieces.Select(c => $"{doc.Title}: {c}").ToList(), ct);

            var old = await _db.KnowledgeChunks
                .Where(c => c.SourceType == doc.SourceType && c.SourceID == doc.SourceID)
                .ToListAsync(ct);
            _db.KnowledgeChunks.RemoveRange(old);

            for (int i = 0; i < pieces.Count; i++)
            {
                _db.KnowledgeChunks.Add(new tblKnowledgeChunk
                {
                    SourceType = doc.SourceType,
                    SourceID = doc.SourceID,
                    SourceTitle = doc.Title,
                    SourceUrl = doc.Url,
                    ChunkIndex = i,
                    Content = pieces[i],
                    ContentHash = hash,
                    EmbeddingModel = _opt.EmbeddingModel,
                    Embedding = VectorHelper.ToBytes(vectors[i])
                });
            }

            await _db.SaveChangesAsync(ct);
            result.DocumentsIndexed++;
            result.ChunksCreated += pieces.Count;
        }

        private static List<IndexDoc> GetBuiltInLibraryGuides() => new()
        {
            new IndexDoc(
                "Guide", 1,
                "Nội quy mượn và trả sách thư viện",
                "/Home/Rules",
                "Nội quy mượn trả sách Thư viện Số Trường Học: " +
                "Mỗi bạn đọc được đăng ký mượn tối đa 3 cuốn sách cùng một thời điểm (bao gồm cả phiếu đang chờ duyệt, đang mượn và trả một phần). " +
                "Thời hạn mượn tiêu chuẩn là 14 ngày cho mỗi lượt mượn, tính từ ngày thủ thư duyệt phiếu mượn chính thức. " +
                "Không được đăng ký mượn trùng cuốn sách đang mượn hoặc đang chờ duyệt. " +
                "Khi có phiếu mượn đã quá hạn chưa hoàn trả, hệ thống sẽ tạm khóa quyền đăng ký mượn sách mới cho đến khi bạn đọc hoàn tất trả sách quá hạn tại thư viện. " +
                "Nếu tài khoản bị khóa, bạn đọc không thể đăng ký mượn sách mới. Bạn đọc cần giữ gìn sách sạch đẹp, không làm rách, không viết vẽ lên sách."
            ),
            new IndexDoc(
                "Guide", 2,
                "Hướng dẫn sử dụng website và quy trình mượn trả trực tuyến",
                "/Home/About",
                "Hướng dẫn tìm kiếm và mượn sách trực tuyến: " +
                "Bước 1: Đăng nhập hoặc đăng ký tài khoản bạn đọc tại mục Đăng Nhập / Đăng Ký trên thanh menu. " +
                "Bước 2: Tìm kiếm sách tại trang chủ hoặc trang Tra cứu sách (/Lookup) theo tên sách, mã sách, thể loại hoặc tác giả. " +
                "Bước 3: Mở trang Chi tiết sách, kiểm tra số lượng khả dụng trên kệ và bấm nút Đăng Ký Mượn Sách. Yêu cầu sẽ tạo phiếu ở trạng thái Chờ duyệt (Pending). " +
                "Bước 4: Sau khi Thủ thư phê duyệt, phiếu chuyển sang Đang mượn và bắt đầu tính hạn trả 14 ngày. " +
                "Bước 5: Khi muốn trả sách, bạn đọc vào Hồ sơ & Phiếu mượn (/Profile), bấm nút Trả sách để gửi yêu cầu (Chờ duyệt trả) rồi mang sách tới quầy thư viện để Thủ thư xác nhận hoàn kho và cấp Mã trả sách (PT)."
            ),
            new IndexDoc(
                "Guide", 3,
                "Quy định cảnh báo quá hạn và theo dõi lịch sử mượn trả",
                "/Profile",
                "Quy định xử lý sách quá hạn và theo dõi lịch sử: " +
                "Hệ thống tự động kiểm tra hạn trả hàng ngày và phân loại mức độ quá hạn: từ 1 đến 3 ngày là mức Nhắc nhở, từ 4 đến 7 ngày là mức Cảnh báo, trên 7 ngày là mức Nghiêm trọng. " +
                "Khi thủ thư gửi thông báo nhắc nhở, bạn đọc sẽ nhận được thông báo ở biểu tượng chuông trên thanh điều hướng (hiển thị tên sách, mã phiếu mượn, số ngày quá hạn và hạn trả). " +
                "Bạn đọc có thể xem toàn bộ danh sách sách quá hạn chưa trả tại mục Sách quá hạn chưa trả (/OverdueBooks) hoặc trong trang Hồ sơ & Phiếu mượn (/Profile), và tra cứu mã phiếu PM/PT tại mục Tra cứu phiếu (/Borrow/Lookup)."
            )
        };

        private static string Hash(string s) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    }
}
