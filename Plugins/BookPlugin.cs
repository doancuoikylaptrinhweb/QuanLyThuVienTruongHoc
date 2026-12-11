using System.ComponentModel;
using System.Text;
using LibraryManagement.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.SemanticKernel;

namespace LibraryManagement.Plugins
{
    public class BookPlugin
    {
        private readonly DataContext _db;
        private readonly ILogger<BookPlugin> _log;

        public BookPlugin(DataContext db, ILogger<BookPlugin> log)
        {
            _db = db;
            _log = log;
        }

        [KernelFunction("search_books")]
        [Description("Tìm kiếm sách đang lưu hành trong thư viện theo tên sách, mã sách (MS...), ISBN hoặc mô tả. Có thể lọc chỉ sách còn trên kệ.")]
        public async Task<string> SearchBooksAsync(
            [Description("Từ khóa tên sách, mã sách hoặc chủ đề cần tìm. Để trống nếu muốn liệt kê các đầu sách tiêu biểu.")] string? keyword = null,
            [Description("Chỉ lấy sách còn bản khả dụng để mượn (true/false).")] bool onlyAvailable = false,
            CancellationToken ct = default)
        {
            _log.LogInformation("Tool Book.search_books: keyword='{Keyword}', onlyAvailable={OnlyAvailable}", keyword, onlyAvailable);

            var categories = await _db.Categories.AsNoTracking().ToDictionaryAsync(c => c.CategoryID, c => c.CategoryName ?? "Chưa phân loại", ct);
            var authors = await _db.Authors.AsNoTracking().ToDictionaryAsync(a => a.AuthorID, a => a.AuthorName ?? "Chưa rõ", ct);

            var query = _db.Books.AsNoTracking().Where(b => b.IsActive == true);
            if (onlyAvailable) query = query.Where(b => b.AvailableQuantity > 0);

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                string kw = keyword.Trim().ToLower();
                query = query.Where(b =>
                    (b.Title != null && b.Title.ToLower().Contains(kw)) ||
                    (b.BookCode != null && b.BookCode.ToLower().Contains(kw)) ||
                    (b.Summary != null && b.Summary.ToLower().Contains(kw)));
            }

            var list = await query
                .OrderByDescending(b => b.AvailableQuantity > 0)
                .ThenBy(b => b.Title)
                .Take(10)
                .Select(b => new { b.BookID, b.BookCode, b.Title, b.CategoryID, b.AuthorID, b.PublishYear, b.Quantity, b.AvailableQuantity })
                .ToListAsync(ct);

            if (list.Count == 0)
                return "Không tìm thấy cuốn sách nào phù hợp trong cơ sở dữ liệu thư viện.";

            var sb = new StringBuilder();
            sb.AppendLine($"Tìm thấy {list.Count} đầu sách:");
            foreach (var b in list)
            {
                string code = !string.IsNullOrWhiteSpace(b.BookCode) ? b.BookCode : $"MS{b.BookID:D4}";
                string cat = categories.TryGetValue(b.CategoryID, out var cn) ? cn : "Khác";
                string auth = authors.TryGetValue(b.AuthorID, out var an) ? an : "Chưa rõ";
                string status = b.AvailableQuantity > 0 ? $"Còn {b.AvailableQuantity}/{b.Quantity} cuốn" : "Tạm hết trên kệ";
                sb.AppendLine($"- [{code}] {b.Title} | Tác giả: {auth} | Thể loại: {cat} | Năm: {b.PublishYear} | Tình trạng: {status} | Link: /Home/Details/{b.BookID}");
            }
            return sb.ToString();
        }

        [KernelFunction("search_books_by_category")]
        [Description("Tìm danh sách các cuốn sách thuộc một thể loại/danh mục cụ thể (ví dụ: Công nghệ thông tin, Văn học, Kỹ năng sống...).")]
        public async Task<string> SearchBooksByCategoryAsync(
            [Description("Tên thể loại hoặc từ khóa danh mục sách.")] string categoryName,
            CancellationToken ct = default)
        {
            _log.LogInformation("Tool Book.search_books_by_category: category='{Category}'", categoryName);
            if (string.IsNullOrWhiteSpace(categoryName))
                return await ListCategoriesAsync(ct);

            string kw = categoryName.Trim().ToLower();
            var matchedCats = await _db.Categories.AsNoTracking()
                .Where(c => c.IsActive && c.CategoryName != null && c.CategoryName.ToLower().Contains(kw))
                .ToListAsync(ct);

            if (matchedCats.Count == 0)
                return $"Không tìm thấy thể loại '{categoryName}'. " + await ListCategoriesAsync(ct);

            var catIds = matchedCats.Select(c => c.CategoryID).ToList();
            var catDict = matchedCats.ToDictionary(c => c.CategoryID, c => c.CategoryName ?? "");
            var authors = await _db.Authors.AsNoTracking().ToDictionaryAsync(a => a.AuthorID, a => a.AuthorName ?? "Chưa rõ", ct);

            var books = await _db.Books.AsNoTracking()
                .Where(b => b.IsActive == true && catIds.Contains(b.CategoryID))
                .OrderBy(b => b.Title)
                .Take(15)
                .ToListAsync(ct);

            if (books.Count == 0)
                return $"Thể loại '{string.Join(", ", catDict.Values)}' hiện chưa có đầu sách nào đang lưu hành.";

            var sb = new StringBuilder();
            sb.AppendLine($"Các sách thuộc thể loại {string.Join(", ", catDict.Values)} ({books.Count} đầu sách):");
            foreach (var b in books)
            {
                string auth = authors.TryGetValue(b.AuthorID, out var an) ? an : "Chưa rõ";
                sb.AppendLine($"- [{b.Code}] {b.Title} | Tác giả: {auth} | Còn: {b.AvailableQuantity}/{b.Quantity} cuốn | Link: /Home/Details/{b.BookID}");
            }
            return sb.ToString();
        }

        [KernelFunction("search_books_by_author")]
        [Description("Tìm các đầu sách của một tác giả cụ thể.")]
        public async Task<string> SearchBooksByAuthorAsync(
            [Description("Tên tác giả cần tìm.")] string authorName,
            CancellationToken ct = default)
        {
            _log.LogInformation("Tool Book.search_books_by_author: author='{Author}'", authorName);
            if (string.IsNullOrWhiteSpace(authorName))
                return "Vui lòng cung cấp tên tác giả cần tìm.";

            string kw = authorName.Trim().ToLower();
            var matchedAuthors = await _db.Authors.AsNoTracking()
                .Where(a => a.IsActive != false && a.AuthorName != null && a.AuthorName.ToLower().Contains(kw))
                .ToListAsync(ct);

            if (matchedAuthors.Count == 0)
                return $"Không tìm thấy tác giả nào khớp với '{authorName}'.";

            var authIds = matchedAuthors.Select(a => a.AuthorID).ToList();
            var authDict = matchedAuthors.ToDictionary(a => a.AuthorID, a => a.AuthorName ?? "");

            var books = await _db.Books.AsNoTracking()
                .Where(b => b.IsActive == true && authIds.Contains(b.AuthorID))
                .OrderBy(b => b.Title)
                .Take(15)
                .ToListAsync(ct);

            if (books.Count == 0)
                return $"Chưa có đầu sách nào đang lưu hành của tác giả '{string.Join(", ", authDict.Values)}'.";

            var sb = new StringBuilder();
            sb.AppendLine($"Sách của tác giả {string.Join(", ", authDict.Values)}:");
            foreach (var b in books)
            {
                sb.AppendLine($"- [{b.Code}] {b.Title} | Năm XB: {b.PublishYear} | Còn: {b.AvailableQuantity}/{b.Quantity} cuốn | Link: /Home/Details/{b.BookID}");
            }
            return sb.ToString();
        }

        [KernelFunction("check_book_availability")]
        [Description("Kiểm tra chính xác một cuốn sách còn trong thư viện hay không và còn bao nhiêu cuốn có thể mượn.")]
        public async Task<string> CheckBookAvailabilityAsync(
            [Description("Tên sách hoặc mã sách (VD: MS0001).")] string bookTitleOrCode,
            CancellationToken ct = default)
        {
            _log.LogInformation("Tool Book.check_book_availability: query='{Query}'", bookTitleOrCode);
            if (string.IsNullOrWhiteSpace(bookTitleOrCode))
                return "Vui lòng cho biết tên sách hoặc mã sách cần kiểm tra tồn kho.";

            string kw = bookTitleOrCode.Trim().ToLower();
            var matched = await _db.Books.AsNoTracking()
                .Where(b => b.IsActive == true &&
                            ((b.Title != null && b.Title.ToLower().Contains(kw)) ||
                             (b.BookCode != null && b.BookCode.ToLower().Contains(kw))))
                .Take(5)
                .ToListAsync(ct);

            if (matched.Count == 0)
                return $"Không tìm thấy sách '{bookTitleOrCode}' trong kho thư viện.";

            var sb = new StringBuilder();
            foreach (var b in matched)
            {
                string state = b.AvailableQuantity > 0
                    ? $"CÒN SÁCH ({b.AvailableQuantity} cuốn khả dụng / tổng {b.Quantity} cuốn)"
                    : $"TẠM HẾT (0/{b.Quantity} cuốn khả dụng)";
                sb.AppendLine($"- [{b.Code}] {b.Title}: {state}. Chi tiết: /Home/Details/{b.BookID}");
            }
            return sb.ToString();
        }

        [KernelFunction("get_book_details")]
        [Description("Lấy thông tin chi tiết đầy đủ của một cuốn sách theo mã sách, ID hoặc tên sách (tác giả, thể loại, NXB, năm XB, số lượng, tóm tắt).")]
        public async Task<string> GetBookDetailsAsync(
            [Description("Mã sách (MS...), BookID hoặc tên sách.")] string bookIdentifier,
            CancellationToken ct = default)
        {
            _log.LogInformation("Tool Book.get_book_details: id='{Id}'", bookIdentifier);
            if (string.IsNullOrWhiteSpace(bookIdentifier))
                return "Vui lòng cung cấp tên sách hoặc mã sách.";

            string raw = bookIdentifier.Trim();
            string kw = raw.ToLower();
            long.TryParse(raw, out long parsedId);

            var book = await _db.Books.AsNoTracking()
                .FirstOrDefaultAsync(b => b.IsActive == true &&
                    ((parsedId > 0 && b.BookID == parsedId) ||
                     (b.BookCode != null && b.BookCode.ToLower() == kw) ||
                     (b.Title != null && b.Title.ToLower().Contains(kw))), ct);

            if (book == null)
                return $"Không tìm thấy thông tin chi tiết cho sách '{bookIdentifier}'.";

            var cat = await _db.Categories.AsNoTracking().FirstOrDefaultAsync(c => c.CategoryID == book.CategoryID, ct);
            var author = await _db.Authors.AsNoTracking().FirstOrDefaultAsync(a => a.AuthorID == book.AuthorID, ct);
            var pub = await _db.Publishers.AsNoTracking().FirstOrDefaultAsync(p => p.PublisherID == book.PublisherID, ct);

            var sb = new StringBuilder();
            sb.AppendLine($"Thông tin chi tiết sách [{book.Code}] {book.Title}:");
            sb.AppendLine($"- Tác giả: {author?.AuthorName ?? "Chưa rõ"}");
            sb.AppendLine($"- Thể loại: {cat?.CategoryName ?? "Chưa phân loại"}");
            sb.AppendLine($"- Nhà xuất bản: {pub?.PublisherName ?? "Chưa rõ"} (Năm XB: {book.PublishYear})");
            sb.AppendLine($"- Tồn kho: Còn {book.AvailableQuantity}/{book.Quantity} cuốn có thể mượn");
            sb.AppendLine($"- Tóm tắt: {(string.IsNullOrWhiteSpace(book.Summary) ? "Đang cập nhật" : book.Summary)}");
            sb.AppendLine($"- Xem chi tiết & đăng ký mượn tại: /Home/Details/{book.BookID}");
            return sb.ToString();
        }

        private async Task<string> ListCategoriesAsync(CancellationToken ct)
        {
            var cats = await _db.Categories.AsNoTracking()
                .Where(c => c.IsActive)
                .Select(c => c.CategoryName)
                .ToListAsync(ct);
            return cats.Count == 0
                ? "Hiện chưa có danh mục thể loại nào."
                : "Các thể loại hiện có: " + string.Join(", ", cats) + ".";
        }
    }
}
