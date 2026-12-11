using System.ComponentModel;
using System.Security.Claims;
using System.Text;
using LibraryManagement.Models;
using LibraryManagement.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.SemanticKernel;

namespace LibraryManagement.Plugins
{
    public class BorrowPlugin
    {
        private readonly DataContext _db;
        private readonly IHttpContextAccessor _http;
        private readonly ILogger<BorrowPlugin> _log;

        public BorrowPlugin(DataContext db, IHttpContextAccessor http, ILogger<BorrowPlugin> log)
        {
            _db = db;
            _http = http;
            _log = log;
        }

        private int GetAuthenticatedUserId()
        {
            var user = _http.HttpContext?.User;
            if (user?.Identity?.IsAuthenticated != true) return 0;

            var idClaim = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                       ?? user.FindFirst("UserID")?.Value;
            return int.TryParse(idClaim, out int uid) ? uid : 0;
        }

        [KernelFunction("lookup_borrow_history")]
        [Description("Tra cứu lịch sử các phiếu mượn trả sách của chính tài khoản độc giả đang đăng nhập. Không dùng để tra cứu người khác.")]
        public async Task<string> LookupBorrowHistoryAsync(CancellationToken ct = default)
        {
            int userId = GetAuthenticatedUserId();
            _log.LogInformation("Tool Borrow.lookup_borrow_history: userId={UserId}", userId);

            if (userId <= 0)
                return "Bạn chưa đăng nhập. Vui lòng đăng nhập tài khoản độc giả để xem lịch sử mượn sách cá nhân tại /Auth/Login.";

            var tickets = await _db.BorrowTickets.AsNoTracking()
                .Where(t => t.UserID == userId)
                .OrderByDescending(t => t.TicketID)
                .Take(10)
                .ToListAsync(ct);

            if (tickets.Count == 0)
                return "Tài khoản của bạn hiện chưa có phiếu mượn sách nào.";

            var ticketIds = tickets.Select(t => t.TicketID).ToList();
            var details = await _db.BorrowDetails.AsNoTracking()
                .Where(d => ticketIds.Contains(d.TicketID))
                .ToListAsync(ct);
            var bookIds = details.Select(d => d.BookID).Distinct().ToList();
            var books = await _db.Books.AsNoTracking()
                .Where(b => bookIds.Contains(b.BookID))
                .ToDictionaryAsync(b => b.BookID, b => b.Title ?? $"Sách #{b.BookID}", ct);

            var sb = new StringBuilder();
            sb.AppendLine($"Lịch sử mượn sách gần nhất của bạn ({tickets.Count} phiếu):");
            foreach (var t in tickets)
            {
                var tBooks = details.Where(d => d.TicketID == t.TicketID)
                    .Select(d => books.TryGetValue(d.BookID, out var title) ? title : $"Sách #{d.BookID}");
                sb.AppendLine($"- [{t.Code}] Trạng thái: {t.Status} | Ngày mượn: {t.BorrowDate:dd/MM/yyyy} | Hạn trả: {t.DueDate:dd/MM/yyyy} | Sách: {string.Join(", ", tBooks)}");
            }
            sb.AppendLine("Xem đầy đủ tại: /Profile");
            return sb.ToString();
        }

        [KernelFunction("lookup_current_borrowed_books")]
        [Description("Tra cứu danh sách các cuốn sách hiện đang mượn, đang chờ duyệt hoặc trả một phần của chính người dùng đang đăng nhập.")]
        public async Task<string> LookupCurrentBorrowedBooksAsync(CancellationToken ct = default)
        {
            int userId = GetAuthenticatedUserId();
            _log.LogInformation("Tool Borrow.lookup_current_borrowed_books: userId={UserId}", userId);

            if (userId <= 0)
                return "Bạn chưa đăng nhập. Vui lòng đăng nhập để kiểm tra danh sách sách bạn đang mượn.";

            var activeTickets = await _db.BorrowTickets.AsNoTracking()
                .Where(t => t.UserID == userId &&
                            (t.Status == "Pending" || t.Status == "Đang mượn" || t.Status == "Trả một phần" || t.Status == "Chờ duyệt trả" || t.Status == "Quá hạn"))
                .OrderByDescending(t => t.TicketID)
                .ToListAsync(ct);

            if (activeTickets.Count == 0)
                return "Hiện tại bạn không có cuốn sách nào đang mượn hoặc chờ duyệt.";

            var ticketIds = activeTickets.Select(t => t.TicketID).ToList();
            var details = await _db.BorrowDetails.AsNoTracking()
                .Where(d => ticketIds.Contains(d.TicketID) && !d.IsReturned)
                .ToListAsync(ct);
            var bookIds = details.Select(d => d.BookID).Distinct().ToList();
            var books = await _db.Books.AsNoTracking()
                .Where(b => bookIds.Contains(b.BookID))
                .ToDictionaryAsync(b => b.BookID, b => b.Title ?? $"Sách #{b.BookID}", ct);

            var sb = new StringBuilder();
            sb.AppendLine("Các sách bạn đang mượn / đang xử lý:");
            foreach (var t in activeTickets)
            {
                var unreturned = details.Where(d => d.TicketID == t.TicketID)
                    .Select(d => books.TryGetValue(d.BookID, out var title) ? title : $"Sách #{d.BookID}")
                    .ToList();
                if (unreturned.Count == 0) continue;

                string statusLabel = t.Status == "Pending" ? "Chờ thủ thư duyệt" : (t.Status ?? "Đang mượn");
                sb.AppendLine($"- Phiếu {t.Code} ({statusLabel}) | Hạn trả: {t.DueDate:dd/MM/yyyy} | Sách: {string.Join(", ", unreturned)}");
            }
            sb.AppendLine("Chi tiết tại: /Profile");
            return sb.ToString();
        }

        [KernelFunction("check_due_date")]
        [Description("Kiểm tra ngày hạn trả và số ngày còn lại (hoặc số ngày quá hạn) của các phiếu đang mượn thuộc tài khoản đang đăng nhập.")]
        public async Task<string> CheckDueDateAsync(CancellationToken ct = default)
        {
            int userId = GetAuthenticatedUserId();
            _log.LogInformation("Tool Borrow.check_due_date: userId={UserId}", userId);

            if (userId <= 0)
                return "Bạn chưa đăng nhập. Vui lòng đăng nhập để kiểm tra hạn trả sách của mình.";

            var activeTickets = await _db.BorrowTickets.AsNoTracking()
                .Where(t => t.UserID == userId &&
                            (t.Status == "Đang mượn" || t.Status == "Trả một phần" || t.Status == "Chờ duyệt trả" || t.Status == "Quá hạn"))
                .OrderBy(t => t.DueDate)
                .ToListAsync(ct);

            if (activeTickets.Count == 0)
                return "Bạn hiện không có phiếu nào đang mượn cần theo dõi hạn trả.";

            DateTime today = DateTime.Today;
            var sb = new StringBuilder();
            sb.AppendLine("Thông tin hạn trả các phiếu đang mượn:");
            foreach (var t in activeTickets)
            {
                int diff = (t.DueDate.Date - today).Days;
                string remainText = diff > 0
                    ? $"Còn {diff} ngày"
                    : (diff == 0 ? "Hôm nay là hạn trả" : $"Đã quá hạn {Math.Abs(diff)} ngày");
                sb.AppendLine($"- Phiếu {t.Code}: Hạn trả {t.DueDate:dd/MM/yyyy} ({remainText}) | Trạng thái: {t.Status}");
            }
            return sb.ToString();
        }

        [KernelFunction("check_overdue_status")]
        [Description("Kiểm tra tài khoản đang đăng nhập có sách quá hạn chưa trả hay không, gồm số ngày quá hạn và mức độ cảnh báo.")]
        public async Task<string> CheckOverdueStatusAsync(CancellationToken ct = default)
        {
            int userId = GetAuthenticatedUserId();
            _log.LogInformation("Tool Borrow.check_overdue_status: userId={UserId}", userId);

            if (userId <= 0)
                return "Bạn chưa đăng nhập. Vui lòng đăng nhập để kiểm tra tình trạng quá hạn cá nhân.";

            DateTime today = DateTime.Today;
            var tickets = await _db.BorrowTickets.AsNoTracking()
                .Where(t => t.UserID == userId &&
                            t.Status != "Đã trả" && t.Status != "Từ chối" && t.Status != "Đã hủy" && t.Status != "Pending" &&
                            t.DueDate < today)
                .ToListAsync(ct);

            if (tickets.Count == 0)
                return "Bạn hiện không có cuốn sách nào bị quá hạn trả.";

            var ticketIds = tickets.Select(t => t.TicketID).ToList();
            var details = await _db.BorrowDetails.AsNoTracking()
                .Where(d => ticketIds.Contains(d.TicketID) && !d.IsReturned)
                .ToListAsync(ct);

            if (details.Count == 0)
                return "Tất cả các sách trong phiếu của bạn đã được hoàn trả.";

            var bookIds = details.Select(d => d.BookID).Distinct().ToList();
            var books = await _db.Books.AsNoTracking()
                .Where(b => bookIds.Contains(b.BookID))
                .ToDictionaryAsync(b => b.BookID, b => b.Title ?? $"Sách #{b.BookID}", ct);

            var sb = new StringBuilder();
            sb.AppendLine($"Bạn hiện có sách quá hạn chưa trả:");
            foreach (var t in tickets)
            {
                var unreturned = details.Where(d => d.TicketID == t.TicketID)
                    .Select(d => books.TryGetValue(d.BookID, out var title) ? title : $"Sách #{d.BookID}")
                    .ToList();
                if (unreturned.Count == 0) continue;

                int overdueDays = Math.Max(1, (today - t.DueDate.Date).Days);
                string severity = OverdueWarningService.ClassifySeverity(overdueDays);
                sb.AppendLine($"- Phiếu {t.Code}: Quá hạn {overdueDays} ngày (Mức: {severity}) | Hạn trả: {t.DueDate:dd/MM/yyyy} | Sách chưa trả: {string.Join(", ", unreturned)}");
            }
            sb.AppendLine("Xem chi tiết và gửi yêu cầu trả sách tại: /OverdueBooks");
            return sb.ToString();
        }
    }
}
