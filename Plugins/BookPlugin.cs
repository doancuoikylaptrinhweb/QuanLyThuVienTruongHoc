using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LibraryManagement.Models;
using LibraryManagement.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.SemanticKernel;

namespace LibraryManagement.Plugins
{
    public class BookPlugin
    {
        private readonly DataContext _db;
        private readonly BookInventoryService _inventory;
        private readonly ILogger<BookPlugin> _log;

        public BookPlugin(DataContext db, BookInventoryService inventory, ILogger<BookPlugin> log)
        {
            _db = db;
            _inventory = inventory;
            _log = log;
        }

        private static string FormatInventoryStatus(BookInventorySnapshot? snap)
        {
            if (snap == null || !snap.HasValidInventory)
            {
                return "Chưa đủ dữ liệu tồn kho hợp lệ trong hệ thống";
            }

            string baseText = snap.ComputedAvailableQuantity > 0
                ? $"CÒN {snap.ComputedAvailableQuantity} cuốn có thể cho mượn ngay (Tổng kho: {snap.TotalQuantity} cuốn | Đang mượn thực tế: {snap.ActualBorrowedCount} cuốn)"
                : $"TẠM HẾT (0 cuốn có thể cho mượn | Tổng kho: {snap.TotalQuantity} cuốn | Đang mượn thực tế: {snap.ActualBorrowedCount} cuốn)";

            if (snap.PendingCount > 0)
            {
                baseText += $" | Đang chờ duyệt: {snap.PendingCount} yêu cầu (chưa trừ kho)";
            }

            return baseText;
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

        private static bool Matches(string? source, string rawLower, string normTerm)
        {
            if (string.IsNullOrWhiteSpace(source)) return false;
            if (source.ToLowerInvariant().Contains(rawLower)) return true;
            return !string.IsNullOrEmpty(normTerm) && NormalizeText(source).Contains(normTerm);
        }

        [KernelFunction("search_books")]
        [Description("Tìm kiếm sách đang lưu hành trong thư viện theo tên sách, mã sách (MS...), tác giả, thể loại hoặc mô tả (hỗ trợ tiếng Việt không dấu).")]
        public async Task<string> SearchBooksAsync(
            [Description("Từ khóa tên sách, mã sách, tác giả hoặc chủ đề cần tìm. Để trống nếu muốn xem các đầu sách hiện có.")] string? keyword = null,
            [Description("Chỉ lấy sách còn bản khả dụng để mượn (true/false).")] bool onlyAvailable = false,
            CancellationToken ct = default)
        {
            _log.LogInformation("Tool Book.search_books: keyword='{Keyword}', onlyAvailable={OnlyAvailable}", keyword, onlyAvailable);

            var categories = await _db.Categories.AsNoTracking().ToDictionaryAsync(c => c.CategoryID, c => c.CategoryName ?? "Chưa phân loại", ct);
            var authors = await _db.Authors.AsNoTracking().ToDictionaryAsync(a => a.AuthorID, a => a.AuthorName ?? "Chưa rõ", ct);

            var allBooks = await _db.Books.AsNoTracking()
                .Where(b => b.IsActive == true)
                .OrderBy(b => b.Title)
                .ToListAsync(ct);

            var snapshots = await _inventory.GetSnapshotsAsync(allBooks.Select(b => b.BookID), ct);

            if (onlyAvailable)
            {
                allBooks = allBooks
                    .Where(b => snapshots.TryGetValue(b.BookID, out var s) && s.HasValidInventory && s.ComputedAvailableQuantity > 0)
                    .ToList();
            }

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                string rawLower = keyword.Trim().ToLowerInvariant();
                string normTerm = NormalizeText(keyword);

                allBooks = allBooks.Where(b =>
                {
                    string cat = categories.TryGetValue(b.CategoryID, out var cn) ? cn : string.Empty;
                    string auth = authors.TryGetValue(b.AuthorID, out var an) ? an : string.Empty;
                    return Matches(b.Title, rawLower, normTerm)
                        || Matches(b.BookCode, rawLower, normTerm)
                        || Matches(b.Code, rawLower, normTerm)
                        || Matches(auth, rawLower, normTerm)
                        || Matches(cat, rawLower, normTerm)
                        || Matches(b.Summary, rawLower, normTerm);
                }).ToList();
            }

            allBooks = allBooks
                .OrderByDescending(b => snapshots.TryGetValue(b.BookID, out var s) && s.ComputedAvailableQuantity > 0)
                .ThenBy(b => b.Title)
                .ToList();

            var list = allBooks.Take(10).ToList();
            if (list.Count == 0)
                return ChatErrorHandler.GetFriendlyMessage(ChatErrorCategory.BookNotFound);

            var sb = new StringBuilder();
            sb.AppendLine($"Tìm thấy {allBooks.Count} đầu sách (hiển thị {list.Count}):");
            foreach (var b in list)
            {
                string cat = categories.TryGetValue(b.CategoryID, out var cn) ? cn : "Khác";
                string auth = authors.TryGetValue(b.AuthorID, out var an) ? an : "Chưa rõ";
                snapshots.TryGetValue(b.BookID, out var snap);
                sb.AppendLine($"- [{b.Code}] {b.Title} | Tác giả: {auth} | Thể loại: {cat} | Năm: {b.PublishYear} | Tồn kho: {FormatInventoryStatus(snap)} | Link: /Book/Detail/{b.BookID}");
            }
            return sb.ToString();
        }

        [KernelFunction("list_categories")]
        [Description("Liệt kê toàn bộ các thể loại/danh mục sách hiện có trong thư viện kèm số lượng đầu sách từng thể loại.")]
        public async Task<string> ListCategoriesToolAsync(CancellationToken ct = default)
        {
            _log.LogInformation("Tool Book.list_categories");
            return await ListCategoriesAsync(ct);
        }

        [KernelFunction("search_books_by_category")]
        [Description("Tìm danh sách các cuốn sách thuộc một thể loại/danh mục cụ thể (hỗ trợ không dấu, VD: cong nghe thong tin, van hoc, ky nang song...).")]
        public async Task<string> SearchBooksByCategoryAsync(
            [Description("Tên thể loại hoặc từ khóa danh mục sách.")] string categoryName,
            CancellationToken ct = default)
        {
            _log.LogInformation("Tool Book.search_books_by_category: category='{Category}'", categoryName);
            if (string.IsNullOrWhiteSpace(categoryName))
                return await ListCategoriesAsync(ct);

            string rawLower = categoryName.Trim().ToLowerInvariant();
            string normTerm = NormalizeText(categoryName);

            var allCats = await _db.Categories.AsNoTracking().Where(c => c.IsActive).ToListAsync(ct);
            var matchedCats = allCats.Where(c => Matches(c.CategoryName, rawLower, normTerm)).ToList();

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

            var snapshots = await _inventory.GetSnapshotsAsync(books.Select(b => b.BookID), ct);
            var sb = new StringBuilder();
            sb.AppendLine($"Các sách thuộc thể loại {string.Join(", ", catDict.Values)} ({books.Count} đầu sách):");
            foreach (var b in books)
            {
                string auth = authors.TryGetValue(b.AuthorID, out var an) ? an : "Chưa rõ";
                snapshots.TryGetValue(b.BookID, out var snap);
                sb.AppendLine($"- [{b.Code}] {b.Title} | Tác giả: {auth} | Tồn kho: {FormatInventoryStatus(snap)} | Link: /Book/Detail/{b.BookID}");
            }
            return sb.ToString();
        }

        [KernelFunction("search_books_by_author")]
        [Description("Tìm các đầu sách của một tác giả cụ thể (hỗ trợ tiếng Việt không dấu).")]
        public async Task<string> SearchBooksByAuthorAsync(
            [Description("Tên tác giả cần tìm.")] string authorName,
            CancellationToken ct = default)
        {
            _log.LogInformation("Tool Book.search_books_by_author: author='{Author}'", authorName);
            if (string.IsNullOrWhiteSpace(authorName))
                return "Vui lòng cung cấp tên tác giả cần tìm.";

            string rawLower = authorName.Trim().ToLowerInvariant();
            string normTerm = NormalizeText(authorName);

            var allAuthors = await _db.Authors.AsNoTracking().Where(a => a.IsActive != false).ToListAsync(ct);
            var matchedAuthors = allAuthors.Where(a => Matches(a.AuthorName, rawLower, normTerm)).ToList();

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

            var snapshots = await _inventory.GetSnapshotsAsync(books.Select(b => b.BookID), ct);
            var sb = new StringBuilder();
            sb.AppendLine($"Sách của tác giả {string.Join(", ", authDict.Values)}:");
            foreach (var b in books)
            {
                snapshots.TryGetValue(b.BookID, out var snap);
                sb.AppendLine($"- [{b.Code}] {b.Title} | Năm XB: {b.PublishYear} | Tồn kho: {FormatInventoryStatus(snap)} | Link: /Book/Detail/{b.BookID}");
            }
            return sb.ToString();
        }

        [KernelFunction("check_book_availability")]
        [Description("Kiểm tra chính xác một cuốn sách còn trong thư viện hay không và còn bao nhiêu cuốn có thể mượn (hỗ trợ không dấu).")]
        public async Task<string> CheckBookAvailabilityAsync(
            [Description("Tên sách hoặc mã sách (VD: MS0001).")] string bookTitleOrCode,
            CancellationToken ct = default)
        {
            _log.LogInformation("Tool Book.check_book_availability: query='{Query}'", bookTitleOrCode);
            if (string.IsNullOrWhiteSpace(bookTitleOrCode))
                return "Vui lòng cho biết tên sách hoặc mã sách cần kiểm tra tồn kho.";

            string rawTrim = bookTitleOrCode.Trim();
            string rawLower = rawTrim.ToLowerInvariant();
            string normTerm = NormalizeText(rawTrim);
            long.TryParse(rawTrim, out long parsedId);

            var activeBooks = await _db.Books.AsNoTracking().Where(b => b.IsActive == true).ToListAsync(ct);
            var matched = activeBooks
                .Where(b =>
                    (parsedId > 0 && b.BookID == parsedId) ||
                    string.Equals(b.BookCode, rawTrim, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(b.Code, rawTrim, StringComparison.OrdinalIgnoreCase) ||
                    Matches(b.Title, rawLower, normTerm) ||
                    Matches(b.BookCode, rawLower, normTerm) ||
                    Matches(b.Code, rawLower, normTerm))
                .Take(5)
                .ToList();

            if (matched.Count == 0)
                return ChatErrorHandler.GetFriendlyMessage(ChatErrorCategory.BookNotFound);

            var snapshots = await _inventory.GetSnapshotsAsync(matched.Select(b => b.BookID), ct);
            var sb = new StringBuilder();
            foreach (var b in matched)
            {
                snapshots.TryGetValue(b.BookID, out var snap);
                sb.AppendLine($"- [{b.Code}] {b.Title}: {FormatInventoryStatus(snap)}. Chi tiết: /Book/Detail/{b.BookID}");
            }
            sb.AppendLine($"Lưu ý: Số lượng trên là tồn kho thực tế của đầu sách tại thư viện (khác với quy định mỗi tài khoản chỉ được mượn tối đa {BookInventoryService.MaxBorrowLimitPerUser} cuốn cùng lúc).");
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
            string rawLower = raw.ToLowerInvariant();
            string normTerm = NormalizeText(raw);
            long.TryParse(raw, out long parsedId);

            var activeBooks = await _db.Books.AsNoTracking().Where(b => b.IsActive == true).ToListAsync(ct);
            var book = activeBooks.FirstOrDefault(b =>
                (parsedId > 0 && b.BookID == parsedId) ||
                string.Equals(b.BookCode, raw, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(b.Code, raw, StringComparison.OrdinalIgnoreCase) ||
                Matches(b.Title, rawLower, normTerm));

            if (book == null)
                return $"Không tìm thấy thông tin chi tiết cho sách '{bookIdentifier}'.";

            var cat = await _db.Categories.AsNoTracking().FirstOrDefaultAsync(c => c.CategoryID == book.CategoryID, ct);
            var author = await _db.Authors.AsNoTracking().FirstOrDefaultAsync(a => a.AuthorID == book.AuthorID, ct);
            var pub = await _db.Publishers.AsNoTracking().FirstOrDefaultAsync(p => p.PublisherID == book.PublisherID, ct);
            var snap = await _inventory.GetSnapshotAsync(book.BookID, ct);

            var sb = new StringBuilder();
            sb.AppendLine($"Thông tin chi tiết sách [{book.Code}] {book.Title}:");
            sb.AppendLine($"- Tác giả: {author?.AuthorName ?? "Chưa rõ"}");
            sb.AppendLine($"- Thể loại: {cat?.CategoryName ?? "Chưa phân loại"}");
            sb.AppendLine($"- Nhà xuất bản: {pub?.PublisherName ?? "Chưa rõ"} (Năm XB: {book.PublishYear})");
            sb.AppendLine($"- Tồn kho: {FormatInventoryStatus(snap)}");
            sb.AppendLine($"- Tóm tắt: {(string.IsNullOrWhiteSpace(book.Summary) ? "Đang cập nhật" : book.Summary)}");
            sb.AppendLine($"- Xem chi tiết & đăng ký mượn tại: /Book/Detail/{book.BookID}");
            return sb.ToString();
        }

        /// <summary>
        /// Trả lời trực tiếp từ SQL Server cho các câu hỏi kiểm tra số lượng tồn kho rõ ràng có chứa tên hoặc mã sách.
        /// </summary>
        public async Task<string?> TryAnswerDirectStockQuestionAsync(string normalizedQuestion, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(normalizedQuestion))
                return null;

            var activeBooks = await _db.Books.AsNoTracking()
                .Where(b => b.IsActive == true)
                .ToListAsync(ct);

            if (activeBooks.Count == 0)
                return null;

            // 1. Ưu tiên khớp chính xác theo mã sách (VD: MS0005)
            var codeMatch = Regex.Match(normalizedQuestion, @"\bms\s*0*(\d+)\b", RegexOptions.IgnoreCase);
            List<tblBook> matched = new();

            if (codeMatch.Success)
            {
                string compactCode = "ms" + codeMatch.Groups[1].Value.PadLeft(4, '0');
                matched = activeBooks
                    .Where(b => string.Equals(NormalizeText(b.BookCode ?? b.Code), compactCode, StringComparison.OrdinalIgnoreCase)
                             || NormalizeText(b.Code) == compactCode)
                    .ToList();
            }

            // 2. Nếu chưa khớp theo mã sách, khớp theo tên sách xuất hiện trong câu hỏi
            if (matched.Count == 0)
            {
                matched = activeBooks
                    .Where(b =>
                    {
                        string normTitle = NormalizeText(b.Title);
                        if (normTitle.Length >= 3 && normalizedQuestion.Contains(normTitle))
                            return true;

                        // Bỏ phần ngoặc đơn như "(The Godfather)" hoặc "(1990)" để khớp tên ngắn gọn
                        string shortTitle = Regex.Replace(normTitle, @"\([^)]*\)", "").Trim();
                        return shortTitle.Length >= 3 && normalizedQuestion.Contains(shortTitle);
                    })
                    .OrderByDescending(b => (b.Title ?? string.Empty).Length)
                    .Take(5)
                    .ToList();
            }

            if (matched.Count == 0)
                return null;

            var snapshots = await _inventory.GetSnapshotsAsync(matched.Select(b => b.BookID), ct);
            var authors = await _db.Authors.AsNoTracking().ToDictionaryAsync(a => a.AuthorID, a => a.AuthorName ?? "Chưa rõ", ct);

            var sb = new StringBuilder();
            foreach (var b in matched)
            {
                snapshots.TryGetValue(b.BookID, out var snap);
                string auth = authors.TryGetValue(b.AuthorID, out var an) ? an : "Chưa rõ";

                if (snap == null || !snap.HasValidInventory)
                {
                    sb.AppendLine($"- **[{b.Code}] {b.Title}** (Tác giả: {auth}): Chưa đủ dữ liệu tồn kho hợp lệ trong hệ thống để xác định số lượng có thể cho mượn. [Xem chi tiết](/Book/Detail/{b.BookID})");
                    continue;
                }

                sb.AppendLine($"- **[{b.Code}] {b.Title}** (Tác giả: {auth}):");
                sb.AppendLine($"  - Tổng số bản trong kho: **{snap.TotalQuantity} cuốn**");
                sb.AppendLine($"  - Đang được mượn thực tế: **{snap.ActualBorrowedCount} cuốn**");
                sb.AppendLine($"  - **Số lượng có thể cho mượn ngay: {snap.ComputedAvailableQuantity} cuốn**");
                if (snap.PendingCount > 0)
                {
                    sb.AppendLine($"  - Yêu cầu đang chờ duyệt: {snap.PendingCount} yêu cầu (chưa trừ kho)");
                }
                sb.AppendLine($"  - [Xem chi tiết](/Book/Detail/{b.BookID})");
            }

            sb.AppendLine($"\n*Lưu ý: Đây là tồn kho thực tế của đầu sách; mỗi tài khoản độc giả được mượn tối đa {BookInventoryService.MaxBorrowLimitPerUser} cuốn cùng lúc.*");
            return sb.ToString();
        }

        private async Task<string> ListCategoriesAsync(CancellationToken ct)
        {
            var cats = await _db.Categories.AsNoTracking()
                .Where(c => c.IsActive)
                .OrderBy(c => c.CategoryName)
                .ToListAsync(ct);

            if (cats.Count == 0)
                return "Hiện chưa có danh mục thể loại nào.";

            var counts = await _db.Books.AsNoTracking()
                .Where(b => b.IsActive == true)
                .GroupBy(b => b.CategoryID)
                .Select(g => new { CategoryID = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.CategoryID, x => x.Count, ct);

            var sb = new StringBuilder();
            sb.AppendLine($"Thư viện hiện có {cats.Count} thể loại sách:");
            foreach (var c in cats)
            {
                int cnt = counts.TryGetValue(c.CategoryID, out int n) ? n : 0;
                sb.AppendLine($"- {c.CategoryName} ({cnt} đầu sách)");
            }
            return sb.ToString();
        }
    }
}
