using System.ComponentModel;
using System.Security.Claims;
using System.Text;
using LibraryManagement.Services;
using Microsoft.SemanticKernel;

namespace LibraryManagement.Plugins
{
    public class BorrowPlugin
    {
        private readonly PersonalBorrowService _borrowService;
        private readonly BorrowExtensionService _extensionService;
        private readonly IHttpContextAccessor _http;
        private readonly ILogger<BorrowPlugin> _log;

        public BorrowPlugin(
            PersonalBorrowService borrowService,
            BorrowExtensionService extensionService,
            IHttpContextAccessor http,
            ILogger<BorrowPlugin> log)
        {
            _borrowService = borrowService;
            _extensionService = extensionService;
            _http = http;
            _log = log;
        }

        private enum AuthResolveStatus
        {
            Ok,
            NotAuthenticated,
            InvalidClaims
        }

        private (AuthResolveStatus Status, int UserId, string? ErrorMessage) ResolveCurrentUser()
        {
            var httpContext = _http.HttpContext;
            var user = httpContext?.User;

            if (user?.Identity?.IsAuthenticated != true)
            {
                return (AuthResolveStatus.NotAuthenticated, 0,
                    "Bạn chưa đăng nhập. Vui lòng [Đăng nhập tại đây](/Auth/Login) để tra cứu phiếu mượn và lịch sử mượn sách cá nhân.");
            }

            var idClaim = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                       ?? user.FindFirst("UserID")?.Value;

            if (!int.TryParse(idClaim, out int uid) || uid <= 0)
            {
                _log.LogError(
                    "BorrowPlugin: Người dùng đã xác thực (Name={Name}) nhưng không đọc được UserID hợp lệ từ Claims (NameIdentifier='{ClaimValue}').",
                    user.Identity?.Name, idClaim);
                return (AuthResolveStatus.InvalidClaims, 0,
                    "Phiên đăng nhập hiện tại bị thiếu thông tin định danh tài khoản (UserID). Vui lòng đăng xuất và đăng nhập lại tại /Auth/Login để đồng bộ phiên.");
            }

            return (AuthResolveStatus.Ok, uid, null);
        }

        private async Task<(PersonalBorrowSummary? Summary, string? ErrorMessage)> LoadCurrentUserSummaryAsync(
            string actionName,
            CancellationToken ct)
        {
            var (status, userId, authError) = ResolveCurrentUser();
            _log.LogInformation("Tool Borrow.{Action}: authStatus={Status}, userId={UserId}", actionName, status, userId);

            if (status != AuthResolveStatus.Ok)
            {
                return (null, authError);
            }

            var summary = await _borrowService.GetSummaryAsync(userId, ct);
            if (summary == null)
            {
                _log.LogError("BorrowPlugin.{Action}: Không tìm thấy bản ghi tblUser cho UserID={UserId} dù đã xác thực.", actionName, userId);
                return (null, "Không tìm thấy thông tin tài khoản của bạn trong hệ thống. Vui lòng đăng nhập lại tại /Auth/Login.");
            }

            return (summary, null);
        }

        private static string FormatDueStatus(BorrowedBookItem item)
        {
            if (item.IsPending)
            {
                return "Đang chờ thủ thư duyệt (chưa bắt đầu tính hạn trả)";
            }

            if (item.IsOverdue)
            {
                string severity = OverdueWarningService.ClassifySeverity(item.OverdueDays);
                return $"QUÁ HẠN {item.OverdueDays} ngày (Mức: {severity})";
            }

            if (item.DaysRemaining == 0)
            {
                return "Hạn trả là HÔM NAY";
            }

            return $"Còn {item.DaysRemaining} ngày";
        }

        private static string FormatLimitGuidance(PersonalBorrowSummary s)
        {
            if (!s.IsAccountActive)
            {
                return "Tài khoản hiện đang bị khóa hoặc tạm ngừng hoạt động, không thể đăng ký mượn thêm sách.";
            }

            if (s.HasOverdueBooks)
            {
                return $"Bạn đang giữ **{s.TotalHeldBookCount}/{s.MaxBorrowLimit} cuốn** và có **{s.OverdueBooks.Count} cuốn quá hạn** chưa trả ([Xem sách quá hạn](/OverdueBooks)). Theo quy định, bạn cần trả sách quá hạn trước khi mượn thêm.";
            }

            if (s.HasReachedLimit)
            {
                return $"Bạn đang mượn/giữ **{s.TotalHeldBookCount}/{s.MaxBorrowLimit} cuốn** — **đã đạt giới hạn mượn tối đa** (còn được mượn thêm **0 cuốn**). Vui lòng trả bớt sách trước khi đăng ký mượn thêm.";
            }

            return $"Bạn đang mượn/giữ **{s.TotalHeldBookCount}/{s.MaxBorrowLimit} cuốn** — **còn được phép mượn thêm {s.RemainingQuota} cuốn**.";
        }

        [KernelFunction("get_my_borrow_summary")]
        [Description("CHỈ dùng khi người dùng hỏi về phiếu mượn, số sách đang mượn của CHÍNH tài khoản đang đăng nhập. KHÔNG dùng cho câu hỏi chung về nội quy hay phí phạt.")]
        public async Task<string> GetMyBorrowSummaryAsync(CancellationToken ct = default)
        {
            var (s, err) = await LoadCurrentUserSummaryAsync("get_my_borrow_summary", ct);
            if (err != null || s == null) return err!;

            var sb = new StringBuilder();
            sb.AppendLine($"Thông tin mượn sách của tài khoản **{s.FullName}** ({s.UserCode}):");
            sb.AppendLine($"- Đang mượn thực tế: **{s.CurrentlyBorrowedBookCount} cuốn**");
            if (s.PendingBookCount > 0)
            {
                sb.AppendLine($"- Đang chờ duyệt: **{s.PendingBookCount} cuốn**");
            }
            sb.AppendLine($"- {FormatLimitGuidance(s)}");

            if (s.ActiveBooks.Count > 0)
            {
                sb.AppendLine("\n**Danh sách sách đang mượn:**");
                int idx = 1;
                foreach (var b in s.ActiveBooks)
                {
                    sb.AppendLine($"{idx++}. **[{b.BookCode}] {b.BookTitle}** — Phiếu `{b.TicketCode}` | Trạng thái: {b.TicketStatus} | Ngày mượn: {b.BorrowDate:dd/MM/yyyy} | Hạn trả: **{b.DueDate:dd/MM/yyyy}** ({FormatDueStatus(b)})");
                }
            }

            if (s.PendingBooks.Count > 0)
            {
                sb.AppendLine("\n**Yêu cầu đang chờ duyệt:**");
                foreach (var b in s.PendingBooks)
                {
                    sb.AppendLine($"- **[{b.BookCode}] {b.BookTitle}** — Phiếu `{b.TicketCode}` | Ngày gửi: {b.BorrowDate:dd/MM/yyyy} | Trạng thái: {b.TicketStatus}");
                }
            }

            if (s.ActiveBooks.Count == 0 && s.PendingBooks.Count == 0)
            {
                sb.AppendLine("- Hiện tại bạn không có cuốn sách nào đang mượn hoặc chờ duyệt.");
            }

            sb.AppendLine("\nXem chi tiết tại: [Hồ sơ & Phiếu mượn](/Profile)");
            return sb.ToString();
        }

        [KernelFunction("lookup_borrow_history")]
        [Description("Tra cứu lịch sử các phiếu mượn trả sách của chính tài khoản độc giả đang đăng nhập. Không dùng để tra cứu người khác.")]
        public async Task<string> LookupBorrowHistoryAsync(CancellationToken ct = default)
        {
            var (s, err) = await LoadCurrentUserSummaryAsync("lookup_borrow_history", ct);
            if (err != null || s == null) return err!;

            if (s.RecentTickets.Count == 0)
            {
                return $"Tài khoản **{s.FullName}** ({s.UserCode}) hiện chưa có phiếu mượn sách nào.";
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Lịch sử mượn sách gần nhất của **{s.FullName}** ({s.RecentTickets.Count} phiếu, đang giữ **{s.TotalHeldBookCount}/{s.MaxBorrowLimit} cuốn**):");
            foreach (var t in s.RecentTickets)
            {
                var bookTitles = s.TicketBookTitles.TryGetValue(t.TicketID, out var titles) && titles.Count > 0
                    ? string.Join(", ", titles)
                    : "Chưa rõ sách";
                string retInfo = !string.IsNullOrWhiteSpace(t.ReturnCode) ? $" | Mã trả: {t.ReturnCode}" : "";
                sb.AppendLine($"- Phiếu `{t.Code}` | Trạng thái: **{t.Status}** | Ngày mượn: {t.BorrowDate:dd/MM/yyyy} | Hạn trả: {t.DueDate:dd/MM/yyyy}{retInfo} | Sách: {bookTitles}");
            }
            sb.AppendLine("Xem đầy đủ tại: [Hồ sơ & Phiếu mượn](/Profile)");
            return sb.ToString();
        }

        [KernelFunction("check_borrow_eligibility")]
        [Description("Kiểm tra tài khoản đang đăng nhập có đủ điều kiện mượn thêm sách hay không và còn được mượn thêm bao nhiêu cuốn (trên giới hạn tối đa 3 cuốn).")]
        public async Task<string> CheckBorrowEligibilityAsync(CancellationToken ct = default)
        {
            var (s, err) = await LoadCurrentUserSummaryAsync("check_borrow_eligibility", ct);
            if (err != null || s == null) return err!;

            var sb = new StringBuilder();
            sb.AppendLine($"Tình trạng hạn mức mượn sách của **{s.FullName}** ({s.UserCode}):");
            sb.AppendLine($"- {FormatLimitGuidance(s)}");

            if (s.ActiveBooks.Count > 0)
            {
                sb.AppendLine("- Các sách đang mượn:");
                foreach (var b in s.ActiveBooks)
                {
                    sb.AppendLine($"  - [{b.BookCode}] {b.BookTitle} (Phiếu `{b.TicketCode}`, hạn trả {b.DueDate:dd/MM/yyyy})");
                }
            }

            return sb.ToString();
        }

        [KernelFunction("lookup_current_borrowed_books")]
        [Description("Tra cứu danh sách và số lượng các cuốn sách hiện đang mượn hoặc đang chờ duyệt của chính người dùng đang đăng nhập.")]
        public async Task<string> LookupCurrentBorrowedBooksAsync(CancellationToken ct = default)
        {
            return await GetMyBorrowSummaryAsync(ct);
        }

        [KernelFunction("check_due_date")]
        [Description("Kiểm tra ngày hạn trả và số ngày còn lại (hoặc số ngày quá hạn) của từng cuốn sách đang mượn thuộc tài khoản đang đăng nhập.")]
        public async Task<string> CheckDueDateAsync(CancellationToken ct = default)
        {
            var (s, err) = await LoadCurrentUserSummaryAsync("check_due_date", ct);
            if (err != null || s == null) return err!;

            if (s.ActiveBooks.Count == 0)
            {
                return $"Tài khoản **{s.FullName}** hiện không có cuốn sách nào đang mượn cần theo dõi hạn trả.";
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Hạn trả từng cuốn sách đang mượn của **{s.FullName}** ({s.ActiveBooks.Count} cuốn):");
            int idx = 1;
            foreach (var b in s.ActiveBooks)
            {
                sb.AppendLine($"{idx++}. **[{b.BookCode}] {b.BookTitle}** — Phiếu `{b.TicketCode}` | Ngày mượn: {b.BorrowDate:dd/MM/yyyy} | Hạn trả: **{b.DueDate:dd/MM/yyyy}** ({FormatDueStatus(b)})");
            }
            sb.AppendLine("\nXem chi tiết tại: [Hồ sơ & Phiếu mượn](/Profile)");
            return sb.ToString();
        }

        [KernelFunction("check_overdue_status")]
        [Description("CHỈ dùng khi người dùng hỏi CHÍNH TÀI KHOẢN CỦA HỌ có sách quá hạn hay không. TUYỆT ĐỐI KHÔNG dùng cho câu hỏi chung về quy định trả sách quá hạn hay mức phí phạt.")]
        public async Task<string> CheckOverdueStatusAsync(CancellationToken ct = default)
        {
            var (s, err) = await LoadCurrentUserSummaryAsync("check_overdue_status", ct);
            if (err != null || s == null) return err!;

            if (!s.HasOverdueBooks)
            {
                if (s.ActiveBooks.Count == 0)
                {
                    return $"Tài khoản **{s.FullName}** hiện không có cuốn sách nào đang mượn và không có sách quá hạn.";
                }

                var nearest = s.ActiveBooks.OrderBy(b => b.DueDate).First();
                return $"Tài khoản **{s.FullName}** hiện **không có cuốn sách nào bị quá hạn trả** (đang mượn {s.ActiveBooks.Count}/{s.MaxBorrowLimit} cuốn; hạn trả gần nhất là **{nearest.DueDate:dd/MM/yyyy}** cho sách **[{nearest.BookCode}] {nearest.BookTitle}**).";
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Tài khoản **{s.FullName}** hiện có **{s.OverdueBooks.Count} cuốn sách quá hạn** chưa trả:");
            foreach (var b in s.OverdueBooks)
            {
                string severity = OverdueWarningService.ClassifySeverity(b.OverdueDays);
                sb.AppendLine($"- **[{b.BookCode}] {b.BookTitle}** — Phiếu `{b.TicketCode}` | Hạn trả: {b.DueDate:dd/MM/yyyy} | **Quá hạn {b.OverdueDays} ngày** (Mức: {severity})");
            }
            sb.AppendLine("\nXem chi tiết và gửi yêu cầu trả sách tại: [Sách quá hạn](/OverdueBooks)");
            return sb.ToString();
        }

        [KernelFunction("get_my_borrowing_tickets")]
        [Description("Tra cứu danh sách các phiếu mượn hiện tại của tài khoản đang đăng nhập (chỉ đọc).")]
        public async Task<string> GetMyBorrowingTicketsAsync(CancellationToken ct = default)
        {
            return await GetMyBorrowSummaryAsync(ct);
        }

        [KernelFunction("get_borrowing_details")]
        [Description("Xem chi tiết từng cuốn sách và hạn trả hiện tại trong các phiếu mượn của tài khoản đang đăng nhập (chỉ đọc).")]
        public async Task<string> GetBorrowingDetailsAsync(CancellationToken ct = default)
        {
            return await CheckDueDateAsync(ct);
        }

        [KernelFunction("check_extension_quota")]
        [Description("CHỈ ĐỌC số lượt gia hạn trực tuyến đã dùng / còn lại của từng phiếu đang mượn thuộc tài khoản đang đăng nhập. KHÔNG thực hiện gia hạn.")]
        public async Task<string> CheckExtensionQuotaAsync(CancellationToken ct = default)
        {
            var (s, err) = await LoadCurrentUserSummaryAsync("check_extension_quota", ct);
            if (err != null || s == null) return err!;

            if (s.ActiveBooks.Count == 0)
            {
                return $"Tài khoản **{s.FullName}** hiện không có phiếu mượn nào đang hoạt động để kiểm tra lượt gia hạn.";
            }

            var grouped = s.ActiveBooks.GroupBy(b => new { b.TicketId, b.TicketCode, b.TicketStatus }).ToList();
            var sb = new StringBuilder();
            sb.AppendLine($"Thông tin lượt gia hạn trực tuyến của tài khoản **{s.FullName}** ({s.UserCode}):");
            foreach (var g in grouped)
            {
                var ticketEntity = s.RecentTickets.FirstOrDefault(t => t.TicketID == g.Key.TicketId)
                                   ?? new LibraryManagement.Models.tblBorrowTicket { TicketID = g.Key.TicketId };
                int usedOnline = await _extensionService.GetOnlineExtensionCountAsync(ticketEntity, ct);
                int remaining = Math.Max(0, BorrowExtensionService.MaxExtensionsPerTicket - usedOnline);
                DateTime latestDue = g.Max(x => x.DueDate);
                string booksStr = string.Join(", ", g.Select(x => $"[{x.BookCode}] {x.BookTitle}"));

                sb.AppendLine($"- Phiếu **`{g.Key.TicketCode}`** | Hạn trả hiện tại: **{latestDue:dd/MM/yyyy}** | Lượt gia hạn Online đã dùng: **{usedOnline}/{BorrowExtensionService.MaxExtensionsPerTicket}** (còn **{remaining} lượt**) | Sách: {booksStr}");
            }

            sb.AppendLine("\n*Lưu ý: Trợ lý AI không thực hiện gia hạn trực tiếp qua hội thoại. Để gia hạn sách, bạn vui lòng liên hệ thủ thư hoặc thực hiện theo các chức năng trên hệ thống thư viện.*");
            return sb.ToString();
        }
    }
}
