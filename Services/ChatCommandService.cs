using System.Net;
using System.Text.RegularExpressions;
using LibraryManagement.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.EntityFrameworkCore;


namespace LibraryManagement.Services
{
    public record ChatActor(int UserId, string UserName, string Role)
    {
        public bool IsStaff => Role == "Admin" || Role == "Librarian";
        public bool IsAdmin => Role == "Admin";
    }

    public class ChatCommand
    {
        public string Kind { get; set; } = string.Empty;
        public Dictionary<string, string> Args { get; set; } = new();

        /// <summary>Chỉ Admin tối cao mới được chạy (giống BookController.Delete).</summary>
        public bool AdminOnly => Kind == "deleteBook";

        public string Arg(string key) => Args.TryGetValue(key, out var v) ? v : string.Empty;
    }

    public record ChatResult(bool Success, string Html, string Target = "");
    public record PendingChatCommand(int UserId, ChatCommand Command, string RawMessage);

    /// <summary>
    /// Chatbot thao tác dữ liệu AN TOÀN: KHÔNG chạy SQL tự do từ câu chat.
    /// Câu lệnh được phân tích thành một "lệnh" thuộc danh sách cố định, mỗi lệnh chạy bằng EF Core
    /// theo đúng quy tắc nghiệp vụ của các Controller quản trị. Luồng: Parse -> Preview -> Xác nhận -> Thực thi -> Ghi nhật ký.
    /// </summary>
    public class ChatCommandService
    {
        private readonly DataContext _db;
        private readonly IMemoryCache _cache;

        private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly TimeSpan PendingTtl = TimeSpan.FromMinutes(5);

        // Câu mở đầu "giống lệnh ghi" (không gồm các từ dễ nhầm với câu hỏi thường như "trả sách", "hiện").
        private static readonly Regex WriteIntent = new(
            @"^\s*(thêm|xóa|xoá|sửa|cập\s+nhật|ẩn|gia\s+hạn)\s+(sách|tác\s+giả|thể\s+loại|danh\s+mục|nhà\s+xuất\s+bản|nxb|phiếu)\b", O);

        public ChatCommandService(DataContext db, IMemoryCache cache)
        {
            _db = db;
            _cache = cache;
        }

        private static string E(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);

        public static string NormalizeInput(string msg) =>
            (msg ?? string.Empty).Replace('“', '"').Replace('”', '"').Replace('„', '"').Replace('‟', '"').Trim();

        // =====================================================================
        // 1. PHÂN TÍCH CÂU LỆNH
        // =====================================================================
        public bool LooksLikeWriteCommand(string message)
        {
            string msg = NormalizeInput(message);
            return WriteIntent.IsMatch(msg) || Parse(msg) != null;
        }

        public ChatCommand? Parse(string message)
        {
            string msg = NormalizeInput(message);
            Match m;

            // thêm sách "Tên" tác giả "A" thể loại "B" nxb "C" năm 2024 số lượng 5
            m = Regex.Match(msg, @"^thêm\s+sách\s+""(?<title>[^""]+)""(?<rest>.*)$", O);
            if (m.Success)
            {
                string rest = m.Groups["rest"].Value;
                var c = new ChatCommand { Kind = "addBook" };
                c.Args["title"] = m.Groups["title"].Value.Trim();
                Put(c, "author", rest, @"tác\s+giả\s+""([^""]+)""");
                Put(c, "category", rest, @"(?:thể\s+loại|danh\s+mục)\s+""([^""]+)""");
                Put(c, "publisher", rest, @"(?:nhà\s+xuất\s+bản|nxb)\s+""([^""]+)""");
                Put(c, "year", rest, @"năm\s+(\d{4})");
                Put(c, "qty", rest, @"(?:số\s+lượng|sl)\s+(\d+)");
                return c;
            }

            // sửa sách MS0002 số lượng 12 | tên "Mới" | năm 2020
            m = Regex.Match(msg, @"^(?:sửa|cập\s+nhật|đổi)\s+sách\s+(?<code>MS\d+)\s+(?<rest>.+)$", O);
            if (m.Success)
            {
                string rest = m.Groups["rest"].Value;
                var c = new ChatCommand { Kind = "editBook" };
                c.Args["code"] = m.Groups["code"].Value.ToUpperInvariant();
                Put(c, "qty", rest, @"(?:số\s+lượng|sl)\s+(?:thành\s+)?(\d+)");
                Put(c, "title", rest, @"tên\s+(?:thành\s+)?""([^""]+)""");
                Put(c, "year", rest, @"năm\s+(?:thành\s+)?(\d{4})");
                return c;
            }

            m = Regex.Match(msg, @"^ẩn\s+sách\s+(?<code>MS\d+)\s*$", O);
            if (m.Success) return Simple("hideBook", "code", m.Groups["code"].Value);

            m = Regex.Match(msg, @"^(?:hiện|bật)\s+sách\s+(?<code>MS\d+)\s*$", O);
            if (m.Success) return Simple("showBook", "code", m.Groups["code"].Value);

            m = Regex.Match(msg, @"^(?:xóa|xoá)\s+sách\s+(?<code>MS\d+)\s*$", O);
            if (m.Success) return Simple("deleteBook", "code", m.Groups["code"].Value);

            m = Regex.Match(msg, @"^thêm\s+tác\s+giả\s+""(?<name>[^""]+)""(?:\s+(?:mô\s+tả|tiểu\s+sử)\s+""(?<bio>[^""]+)"")?\s*$", O);
            if (m.Success)
            {
                var c = Simple("addAuthor", "name", m.Groups["name"].Value);
                if (m.Groups["bio"].Success) c.Args["bio"] = m.Groups["bio"].Value.Trim();
                return c;
            }

            m = Regex.Match(msg, @"^thêm\s+(?:thể\s+loại|danh\s+mục)\s+""(?<name>[^""]+)""(?:\s+(?:mô\s+tả)\s+""(?<desc>[^""]+)"")?\s*$", O);
            if (m.Success)
            {
                var c = Simple("addCategory", "name", m.Groups["name"].Value);
                if (m.Groups["desc"].Success) c.Args["desc"] = m.Groups["desc"].Value.Trim();
                return c;
            }

            m = Regex.Match(msg, @"^thêm\s+(?:nhà\s+xuất\s+bản|nxb)\s+""(?<name>[^""]+)""(?:\s+địa\s+chỉ\s+""(?<addr>[^""]+)"")?(?:\s+(?:sđt|điện\s+thoại)\s+""?(?<phone>[\d\s.\-+]+)""?)?\s*$", O);
            if (m.Success)
            {
                var c = Simple("addPublisher", "name", m.Groups["name"].Value);
                if (m.Groups["addr"].Success) c.Args["addr"] = m.Groups["addr"].Value.Trim();
                if (m.Groups["phone"].Success) c.Args["phone"] = m.Groups["phone"].Value.Trim();
                return c;
            }

            // gia hạn phiếu PM0004 7 ngày
            m = Regex.Match(msg, @"^gia\s+hạn\s+(?:phiếu\s+)?(?<code>PM\d+)\s+(?<days>\d+)\s*ngày\s*$", O);
            if (m.Success)
            {
                var c = Simple("extendTicket", "code", m.Groups["code"].Value);
                c.Args["days"] = m.Groups["days"].Value;
                return c;
            }

            // trả phiếu PM0004
            m = Regex.Match(msg, @"^trả\s+(?:phiếu\s+)?(?<code>PM\d+)\s*$", O);
            if (m.Success) return Simple("returnTicket", "code", m.Groups["code"].Value);

            return null;
        }

        private static ChatCommand Simple(string kind, string key, string value)
        {
            var c = new ChatCommand { Kind = kind };
            c.Args[key] = key == "code" ? value.Trim().ToUpperInvariant() : value.Trim();
            return c;
        }

        private static void Put(ChatCommand c, string key, string text, string pattern)
        {
            var m = Regex.Match(text, pattern, O);
            if (m.Success) c.Args[key] = m.Groups[1].Value.Trim();
        }

        public static string HelpHtml() =>
            "🛠️ <strong>Lệnh quản trị (Admin / Thủ thư):</strong><br/>" +
            "• <code>thêm sách \"Tên\" tác giả \"A\" thể loại \"B\" nxb \"C\" năm 2024 số lượng 5</code><br/>" +
            "• <code>sửa sách MS0002 số lượng 12</code> · <code>sửa sách MS0002 tên \"Tên mới\"</code> · <code>sửa sách MS0002 năm 2020</code><br/>" +
            "• <code>ẩn sách MS0002</code> · <code>hiện sách MS0002</code><br/>" +
            "• <code>xóa sách MS0002</code> (chỉ Admin)<br/>" +
            "• <code>thêm tác giả \"Tên\" mô tả \"...\"</code> · <code>thêm thể loại \"Tên\"</code> · <code>thêm nxb \"Tên\"</code><br/>" +
            "• <code>gia hạn phiếu PM0004 7 ngày</code> · <code>trả phiếu PM0004</code><br/>" +
            "<em>Tên có khoảng trắng phải đặt trong dấu ngoặc kép. Mọi thao tác đều cần bạn bấm Xác nhận.</em>";

        // =====================================================================
        // 2. LƯU LỆNH CHỜ XÁC NHẬN (dùng 1 lần, gắn với đúng người gõ, hết hạn sau 5 phút)
        // =====================================================================
        public string StorePending(ChatActor actor, ChatCommand cmd, string raw)
        {
            string token = Guid.NewGuid().ToString("N");
            _cache.Set("chatcmd:" + token, new PendingChatCommand(actor.UserId, cmd, raw), PendingTtl);
            return token;
        }

        public PendingChatCommand? TakePending(string? token, ChatActor actor)
        {
            if (string.IsNullOrWhiteSpace(token) || token.Length != 32 || !token.All(Uri.IsHexDigit)) return null;
            string key = "chatcmd:" + token;
            if (!_cache.TryGetValue(key, out PendingChatCommand? pending) || pending == null) return null;
            if (pending.UserId != actor.UserId) return null;   // Token của người khác -> không dùng được
            _cache.Remove(key);                                  // Dùng một lần
            return pending;
        }

        // =====================================================================
        // 3. XEM TRƯỚC (apply = false) / THỰC THI (apply = true)
        // =====================================================================
        public ChatResult Run(ChatCommand c, bool apply)
        {
            return c.Kind switch
            {
                "addBook" => AddBook(c, apply),
                "editBook" => EditBook(c, apply),
                "hideBook" => SetBookActive(c, apply, false),
                "showBook" => SetBookActive(c, apply, true),
                "deleteBook" => DeleteBook(c, apply),
                "addAuthor" => AddAuthor(c, apply),
                "addCategory" => AddCategory(c, apply),
                "addPublisher" => AddPublisher(c, apply),
                "extendTicket" => ExtendTicket(c, apply),
                "returnTicket" => ReturnTicket(c, apply),
                _ => Fail("Lệnh không được hỗ trợ.")
            };
        }

        private static ChatResult Fail(string html) => new(false, "⚠️ " + html);
        private static ChatResult Preview(string title, string body) => new(true, $"📝 <strong>{title}</strong><br/>{body}");
        private static ChatResult Done(string html, string target) => new(true, "✅ " + html, target);

        // ---------- Tra cứu ----------
        private tblBook? FindBook(string code)
        {
            code = code.ToUpperInvariant();
            var b = _db.Books.FirstOrDefault(x => x.BookCode == code);
            if (b != null) return b;
            if (int.TryParse(code.Substring(2), out int id))
            {
                b = _db.Books.FirstOrDefault(x => x.BookID == id);
                if (b != null && string.Equals(b.Code, code, StringComparison.OrdinalIgnoreCase)) return b;
            }
            return null;
        }

        private tblBorrowTicket? FindTicket(string code)
        {
            code = code.ToUpperInvariant();
            var t = _db.BorrowTickets.FirstOrDefault(x => x.TicketCode == code);
            if (t != null) return t;
            if (int.TryParse(code.Substring(2), out int id))
            {
                t = _db.BorrowTickets.FirstOrDefault(x => x.TicketID == id);
                if (t != null && string.Equals(t.Code, code, StringComparison.OrdinalIgnoreCase)) return t;
            }
            return null;
        }

        private static T? ResolveByName<T>(List<T> candidates, Func<T, string?> nameOf, string name, string label, string addHint, out string? error) where T : class
        {
            error = null;
            var exact = candidates.FirstOrDefault(x => string.Equals(nameOf(x), name, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            if (candidates.Count == 1) return candidates[0];
            if (candidates.Count == 0)
                error = $"Không tìm thấy {label} “{E(name)}”. Hãy thêm trước bằng: <code>{addHint}</code>";
            else
                error = $"Có {candidates.Count} {label} khớp “{E(name)}” ({E(string.Join(", ", candidates.Take(4).Select(nameOf)))}). Vui lòng gõ tên chính xác.";
            return null;
        }

        // ---------- Sách ----------
        private ChatResult AddBook(ChatCommand c, bool apply)
        {
            string title = c.Arg("title");
            if (title.Length == 0 || title.Length > 200) return Fail("Tên sách phải từ 1 đến 200 ký tự.");

            string an = c.Arg("author"), cn = c.Arg("category"), pn = c.Arg("publisher");
            if (an == "" || cn == "" || pn == "")
                return Fail("Thiếu thông tin. Cú pháp: <code>thêm sách \"Tên\" tác giả \"A\" thể loại \"B\" nxb \"C\" năm 2024 số lượng 5</code>");

            int year = DateTime.Now.Year;
            if (c.Args.ContainsKey("year") && (!int.TryParse(c.Arg("year"), out year) || year < 1000 || year > DateTime.Now.Year + 1))
                return Fail("Năm xuất bản không hợp lệ.");

            int qty = 1;
            if (c.Args.ContainsKey("qty") && (!int.TryParse(c.Arg("qty"), out qty) || qty < 1 || qty > 10000))
                return Fail("Số lượng phải từ 1 đến 10000.");

            var author = ResolveByName(_db.Authors.Where(a => a.IsActive != false && a.AuthorName != null && a.AuthorName.Contains(an)).ToList(),
                a => a.AuthorName, an, "tác giả", $"thêm tác giả \"{E(an)}\"", out var err);
            if (author == null) return Fail(err!);

            var category = ResolveByName(_db.Categories.Where(x => x.IsActive && x.CategoryName != null && x.CategoryName.Contains(cn)).ToList(),
                x => x.CategoryName, cn, "thể loại", $"thêm thể loại \"{E(cn)}\"", out err);
            if (category == null) return Fail(err!);

            var publisher = ResolveByName(_db.Publishers.Where(x => x.IsActive != false && x.PublisherName != null && x.PublisherName.Contains(pn)).ToList(),
                x => x.PublisherName, pn, "nhà xuất bản", $"thêm nxb \"{E(pn)}\"", out err);
            if (publisher == null) return Fail(err!);

            var dup = _db.Books.FirstOrDefault(b => b.Title == title && b.AuthorID == author.AuthorID && b.IsActive == true);
            if (dup != null) return Fail($"Sách “{E(title)}” của {E(author.AuthorName)} đã tồn tại với mã <strong>{E(dup.Code)}</strong>. Hãy dùng lệnh <code>sửa sách {E(dup.Code)} số lượng ...</code>.");

            if (!apply)
                return Preview("Xác nhận THÊM sách mới",
                    $"• Tên: <strong>{E(title)}</strong><br/>• Tác giả: {E(author.AuthorName)}<br/>• Thể loại: {E(category.CategoryName)}<br/>• NXB: {E(publisher.PublisherName)}<br/>• Năm: {year} · Số lượng: {qty}");

            var book = new tblBook
            {
                Title = title,
                AuthorID = author.AuthorID,
                CategoryID = category.CategoryID,
                PublisherID = publisher.PublisherID,
                PublishYear = year,
                Quantity = qty,
                AvailableQuantity = qty,
                PostOrder = 1,
                CreatedDate = DateTime.Now,
                IsActive = true
            };
            _db.Books.Add(book);
            _db.SaveChanges();
            book.BookCode = $"MS{book.BookID:D4}";
            _db.SaveChanges();
            return Done($"Đã thêm sách <strong>[{E(book.Code)}] {E(title)}</strong> (kho: {qty}).", book.Code);
        }

        private ChatResult EditBook(ChatCommand c, bool apply)
        {
            var book = FindBook(c.Arg("code"));
            if (book == null) return Fail($"Không tìm thấy sách mã <strong>{E(c.Arg("code"))}</strong>.");

            bool hasQty = c.Args.ContainsKey("qty"), hasTitle = c.Args.ContainsKey("title"), hasYear = c.Args.ContainsKey("year");
            if (!hasQty && !hasTitle && !hasYear)
                return Fail("Chưa có nội dung cần sửa. Ví dụ: <code>sửa sách MS0002 số lượng 12</code>");

            int newQty = book.Quantity, newYear = book.PublishYear;
            string newTitle = book.Title ?? "";
            var lines = new List<string>();

            if (hasQty)
            {
                if (!int.TryParse(c.Arg("qty"), out newQty) || newQty < 0 || newQty > 10000) return Fail("Số lượng phải từ 0 đến 10000.");
                int borrowed = book.Quantity - book.AvailableQuantity;
                if (newQty < borrowed)
                    return Fail($"Không thể đặt tổng kho = {newQty} vì đang có <strong>{borrowed}</strong> cuốn được mượn chưa trả.");
                lines.Add($"• Tổng kho: {book.Quantity} → <strong>{newQty}</strong> (còn trên kệ: {book.AvailableQuantity} → {newQty - borrowed})");
            }
            if (hasTitle)
            {
                newTitle = c.Arg("title");
                if (newTitle.Length == 0 || newTitle.Length > 200) return Fail("Tên sách phải từ 1 đến 200 ký tự.");
                lines.Add($"• Tên: {E(book.Title)} → <strong>{E(newTitle)}</strong>");
            }
            if (hasYear)
            {
                if (!int.TryParse(c.Arg("year"), out newYear) || newYear < 1000 || newYear > DateTime.Now.Year + 1) return Fail("Năm xuất bản không hợp lệ.");
                lines.Add($"• Năm xuất bản: {book.PublishYear} → <strong>{newYear}</strong>");
            }

            if (!apply) return Preview($"Xác nhận SỬA sách [{E(book.Code)}] {E(book.Title)}", string.Join("<br/>", lines));

            int borrowedNow = book.Quantity - book.AvailableQuantity;
            if (hasQty) { book.Quantity = newQty; book.AvailableQuantity = newQty - borrowedNow; }
            if (hasTitle) book.Title = newTitle;
            if (hasYear) book.PublishYear = newYear;
            _db.SaveChanges();
            return Done($"Đã cập nhật sách <strong>[{E(book.Code)}]</strong>:<br/>{string.Join("<br/>", lines)}", book.Code);
        }

        private ChatResult SetBookActive(ChatCommand c, bool apply, bool active)
        {
            var book = FindBook(c.Arg("code"));
            if (book == null) return Fail($"Không tìm thấy sách mã <strong>{E(c.Arg("code"))}</strong>.");
            if ((book.IsActive == true) == active)
                return Fail($"Sách [{E(book.Code)}] đã ở trạng thái {(active ? "đang lưu hành" : "đã ẩn")} rồi.");

            string verb = active ? "HIỆN (cho lưu hành)" : "ẨN khỏi danh mục";
            if (!apply) return Preview($"Xác nhận {verb} sách", $"• [{E(book.Code)}] <strong>{E(book.Title)}</strong>");

            book.IsActive = active;
            _db.SaveChanges();
            return Done($"Đã {(active ? "hiện" : "ẩn")} sách <strong>[{E(book.Code)}] {E(book.Title)}</strong>.", book.Code);
        }

        private ChatResult DeleteBook(ChatCommand c, bool apply)
        {
            var book = FindBook(c.Arg("code"));
            if (book == null) return Fail($"Không tìm thấy sách mã <strong>{E(c.Arg("code"))}</strong>.");

            // Giữ nguyên 3 quy tắc của BookController.Delete
            int unreturned = _db.BorrowDetails.Count(d => d.BookID == book.BookID && !d.IsReturned);
            if (unreturned > 0)
                return Fail($"Không thể xóa [{E(book.Code)}] vì đang có <strong>{unreturned}</strong> cuốn được mượn chưa trả.");

            bool hasHistory = _db.BorrowDetails.Any(d => d.BookID == book.BookID);
            string how = hasHistory
                ? "Sách đã có lịch sử mượn trả nên sẽ được <strong>XÓA MỀM</strong> (ngừng lưu hành, dữ liệu vẫn được giữ)."
                : "Sách chưa từng được mượn nên sẽ bị <strong>XÓA VĨNH VIỄN</strong>, không thể khôi phục.";

            if (!apply) return Preview("⚠️ Xác nhận XÓA sách", $"• [{E(book.Code)}] <strong>{E(book.Title)}</strong><br/>{how}");

            if (hasHistory) { book.IsActive = false; }
            else { _db.Books.Remove(book); }
            _db.SaveChanges();
            return Done(hasHistory
                ? $"Đã ngừng lưu hành (xóa mềm) sách <strong>[{E(book.Code)}] {E(book.Title)}</strong>."
                : $"Đã xóa vĩnh viễn sách <strong>[{E(book.Code)}] {E(book.Title)}</strong>.", book.Code);
        }

        // ---------- Tác giả / Thể loại / NXB ----------
        private ChatResult AddAuthor(ChatCommand c, bool apply)
        {
            string name = c.Arg("name");
            if (name.Length == 0 || name.Length > 200) return Fail("Tên tác giả phải từ 1 đến 200 ký tự.");
            string bio = c.Arg("bio");
            if (bio.Length > 500) return Fail("Mô tả tối đa 500 ký tự.");
            if (_db.Authors.Any(a => a.AuthorName == name && a.IsActive != false)) return Fail($"Tác giả “{E(name)}” đã tồn tại.");

            if (!apply) return Preview("Xác nhận THÊM tác giả", $"• Tên: <strong>{E(name)}</strong>" + (bio != "" ? $"<br/>• Mô tả: {E(bio)}" : ""));
            _db.Authors.Add(new tblAuthor { AuthorName = name, Bio = bio == "" ? null : bio, IsActive = true });
            _db.SaveChanges();
            return Done($"Đã thêm tác giả <strong>{E(name)}</strong>.", name);
        }

        private ChatResult AddCategory(ChatCommand c, bool apply)
        {
            string name = c.Arg("name");
            if (name.Length == 0 || name.Length > 200) return Fail("Tên thể loại phải từ 1 đến 200 ký tự.");
            string desc = c.Arg("desc");
            if (_db.Categories.Any(x => x.CategoryName == name)) return Fail($"Thể loại “{E(name)}” đã tồn tại.");

            if (!apply) return Preview("Xác nhận THÊM thể loại", $"• Tên: <strong>{E(name)}</strong>" + (desc != "" ? $"<br/>• Mô tả: {E(desc)}" : ""));
            _db.Categories.Add(new tblCategory { CategoryName = name, Description = desc == "" ? null : desc, IsActive = true });
            _db.SaveChanges();
            return Done($"Đã thêm thể loại <strong>{E(name)}</strong>.", name);
        }

        private ChatResult AddPublisher(ChatCommand c, bool apply)
        {
            string name = c.Arg("name"), addr = c.Arg("addr"), phone = c.Arg("phone");
            if (name.Length == 0 || name.Length > 200) return Fail("Tên nhà xuất bản phải từ 1 đến 200 ký tự.");
            if (_db.Publishers.Any(x => x.PublisherName == name && x.IsActive != false)) return Fail($"Nhà xuất bản “{E(name)}” đã tồn tại.");

            if (!apply)
                return Preview("Xác nhận THÊM nhà xuất bản",
                    $"• Tên: <strong>{E(name)}</strong>" + (addr != "" ? $"<br/>• Địa chỉ: {E(addr)}" : "") + (phone != "" ? $"<br/>• Điện thoại: {E(phone)}" : ""));
            _db.Publishers.Add(new tblPublisher { PublisherName = name, Address = addr == "" ? null : addr, Phone = phone == "" ? null : phone, IsActive = true });
            _db.SaveChanges();
            return Done($"Đã thêm nhà xuất bản <strong>{E(name)}</strong>.", name);
        }

        // ---------- Phiếu mượn ----------
        private static readonly string[] ActiveStatuses = { "Đang mượn", "Trả một phần", "Quá hạn", "Chờ duyệt trả" };

        private ChatResult ExtendTicket(ChatCommand c, bool apply)
        {
            var t = FindTicket(c.Arg("code"));
            if (t == null) return Fail($"Không tìm thấy phiếu <strong>{E(c.Arg("code"))}</strong>.");
            if (t.Status == null || !ActiveStatuses.Contains(t.Status))
                return Fail($"Phiếu [{E(t.Code)}] đang ở trạng thái “{E(t.Status)}” nên không thể gia hạn.");
            if (!int.TryParse(c.Arg("days"), out int days) || days < 1 || days > 30)
                return Fail("Số ngày gia hạn phải từ 1 đến 30.");

            DateTime newDue = t.DueDate.AddDays(days);
            if (!apply)
                return Preview($"Xác nhận GIA HẠN phiếu [{E(t.Code)}]", $"• Hạn trả: {t.DueDate:dd/MM/yyyy} → <strong>{newDue:dd/MM/yyyy}</strong> (+{days} ngày)");

            t.DueDate = newDue;
            if (t.Status == "Quá hạn" && newDue.Date >= DateTime.Today) t.Status = "Đang mượn";
            _db.SaveChanges();
            return Done($"Đã gia hạn phiếu <strong>[{E(t.Code)}]</strong> đến <strong>{newDue:dd/MM/yyyy}</strong>.", t.Code);
        }

        private ChatResult ReturnTicket(ChatCommand c, bool apply)
        {
            var t = FindTicket(c.Arg("code"));
            if (t == null) return Fail($"Không tìm thấy phiếu <strong>{E(c.Arg("code"))}</strong>.");
            if (t.Status == null || !ActiveStatuses.Contains(t.Status))
                return Fail($"Phiếu [{E(t.Code)}] đang ở trạng thái “{E(t.Status)}” nên không thể nhận trả (phiếu chờ duyệt mượn hãy xử lý ở trang Quản lý mượn/trả).");

            int remaining = _db.BorrowDetails.Count(d => d.TicketID == t.TicketID && !d.IsReturned);
            if (remaining == 0) return Fail($"Mọi cuốn trong phiếu [{E(t.Code)}] đã được trả trước đó.");

            if (!apply)
                return Preview($"Xác nhận NHẬN TRẢ phiếu [{E(t.Code)}]", $"• Hoàn kho <strong>{remaining}</strong> cuốn chưa trả và chuyển phiếu sang “Đã trả”.");

            // Cùng logic với BorrowController.ReturnTicket (cập nhật có điều kiện + hoàn kho đúng 1 lần)
            using var tx = _db.Database.BeginTransaction();
            try
            {
                DateTime now = DateTime.Now;
                string note = "Nhận trả qua Chatbot";
                int returned = 0;
                foreach (var d in _db.BorrowDetails.Where(x => x.TicketID == t.TicketID && !x.IsReturned).ToList())
                {
                    int updated = _db.Database.ExecuteSqlInterpolated(
                        $"UPDATE [dbo].[tblBorrowDetail] SET [IsReturned] = 1, [ReturnDate] = {now}, [Note] = {note} WHERE [DetailID] = {d.DetailID} AND [IsReturned] = 0");
                    if (updated > 0)
                    {
                        _db.Database.ExecuteSqlInterpolated(
                            $"UPDATE [dbo].[tblBook] SET [AvailableQuantity] = [AvailableQuantity] + 1 WHERE [BookID] = {d.BookID}");
                        returned++;
                    }
                }
                t.Status = "Đã trả";
                t.ReturnDate = now;
                if (string.IsNullOrWhiteSpace(t.ReturnCode)) t.ReturnCode = $"PT{t.TicketID:D4}";
                _db.SaveChanges();
                tx.Commit();
                return Done($"Đã nhận trả <strong>{returned}</strong> cuốn của phiếu <strong>[{E(t.Code)}]</strong>. Mã trả: {E(t.ReturnCode)}.", t.Code);
            }
            catch (Exception ex)
            {
                tx.Rollback();
                return Fail($"Lỗi khi nhận trả: {E(ex.Message)}");
            }
        }

        // =====================================================================
        // 4. NHẬT KÝ
        // =====================================================================
        public void Audit(ChatActor? actor, string raw, string action, string target, string resultHtml, bool success)
        {
            try
            {
                string plain = Regex.Replace(resultHtml ?? "", "<[^>]+>", " ");
                plain = WebUtility.HtmlDecode(Regex.Replace(plain, @"\s+", " ").Trim());
                _db.ChatAudits.Add(new tblChatAudit
                {
                    UserID = actor?.UserId,
                    UserName = actor?.UserName,
                    Role = actor?.Role,
                    RawMessage = raw.Length > 1000 ? raw[..1000] : raw,
                    Action = action,
                    Target = target.Length > 200 ? target[..200] : target,
                    Result = plain.Length > 1000 ? plain[..1000] : plain,
                    Success = success,
                    CreatedDate = DateTime.Now
                });
                _db.SaveChanges();
            }
            catch
            {
                // Lỗi ghi nhật ký không được làm hỏng luồng chat
            }
        }
    }
}
