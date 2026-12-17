using System.Text.RegularExpressions;
using LibraryManagement.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace LibraryManagement.Services
{
    public sealed class PendingExtensionRequest
    {
        public int UserId { get; init; }
        public int TicketId { get; init; }
        public string TicketCode { get; init; } = string.Empty;
        public List<string> BookTitles { get; init; } = new();
        public DateTime OldDueDate { get; init; }
        public DateTime NewDueDate { get; init; }
        public int Days { get; init; }
    }

    public sealed class ExtensionOperationResult
    {
        public bool Success { get; init; }
        public bool NeedsConfirmation { get; init; }
        public bool NeedsTicketSelection { get; init; }
        public string Message { get; init; } = string.Empty;
        public PendingExtensionRequest? Pending { get; init; }
    }

    /// <summary>
    /// Dịch vụ xử lý gia hạn phiếu mượn theo đúng quy định của Thư viện Số:
    /// - Chỉ gia hạn trực tuyến tối đa 1 lần / phiếu, thêm tối đa 7 ngày.
    /// - Chỉ áp dụng cho phiếu đang ở trạng thái "Đang mượn" hoặc "Trả một phần", chưa quá hạn và còn sách chưa trả.
    /// - Luôn kiểm tra quyền sở hữu UserID từ ClaimsPrincipal và yêu cầu xác nhận trước khi cập nhật SQL Server.
    /// </summary>
    public class BorrowExtensionService
    {
        public const int MaxExtensionsPerTicket = 1;
        public const int MaxExtensionDays = 7;

        private static readonly string[] ExtendableStatuses = { "Đang mượn", "Trả một phần" };

        private readonly DataContext _db;
        private readonly IMemoryCache _cache;
        private readonly ILogger<BorrowExtensionService> _log;

        public BorrowExtensionService(
            DataContext db,
            IMemoryCache cache,
            ILogger<BorrowExtensionService> log)
        {
            _db = db;
            _cache = cache;
            _log = log;
        }

        private static string PendingCacheKey(int userId) => $"ext_pending_{userId}";

        public bool HasPendingExtension(int userId)
            => userId > 0 && _cache.TryGetValue(PendingCacheKey(userId), out PendingExtensionRequest? _);

        public void CancelPendingExtension(int userId)
        {
            if (userId > 0)
            {
                _cache.Remove(PendingCacheKey(userId));
            }
        }

        public async Task<ExtensionOperationResult> PrepareExtensionAsync(
            int userId,
            string? ticketCodeOrHint = null,
            int days = MaxExtensionDays,
            CancellationToken ct = default)
        {
            if (userId <= 0)
            {
                return new ExtensionOperationResult
                {
                    Success = false,
                    Message = ChatErrorHandler.GetFriendlyMessage(ChatErrorCategory.Unauthenticated)
                };
            }

            if (days < 1 || days > MaxExtensionDays)
            {
                return new ExtensionOperationResult
                {
                    Success = false,
                    Message = $"Theo quy định thư viện, mỗi lần gia hạn trực tuyến chỉ được cộng thêm từ **1 đến {MaxExtensionDays} ngày**."
                };
            }

            var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserID == userId, ct);
            if (user == null || user.IsActive != true)
            {
                return new ExtensionOperationResult
                {
                    Success = false,
                    Message = "Tài khoản của bạn hiện đang bị khóa hoặc không hoạt động, nên không thể gia hạn phiếu mượn."
                };
            }

            tblBorrowTicket? targetTicket = null;

            // 1. Nếu người dùng chỉ định mã phiếu (VD: PM0010) hoặc tên sách
            if (!string.IsNullOrWhiteSpace(ticketCodeOrHint))
            {
                string hint = ticketCodeOrHint.Trim();
                var codeMatch = Regex.Match(hint, @"\bPM\s*0*(\d+)\b", RegexOptions.IgnoreCase);
                if (codeMatch.Success)
                {
                    int parsedId = int.Parse(codeMatch.Groups[1].Value);
                    string normalizedCode = $"PM{parsedId:D4}";
                    targetTicket = await _db.BorrowTickets.AsNoTracking()
                        .FirstOrDefaultAsync(t => t.TicketID == parsedId || t.TicketCode == normalizedCode || t.TicketCode == hint, ct);

                    if (targetTicket == null)
                    {
                        return new ExtensionOperationResult
                        {
                            Success = false,
                            Message = $"Không tìm thấy phiếu mượn có mã **{normalizedCode}** trong hệ thống."
                        };
                    }

                    if (targetTicket.UserID != userId)
                    {
                        _log.LogWarning("BorrowExtensionService: UserID={UserId} cố truy cập gia hạn phiếu {Code} thuộc UserID={OwnerId}",
                            userId, targetTicket.Code, targetTicket.UserID);
                        return new ExtensionOperationResult
                        {
                            Success = false,
                            Message = $"Bạn không có quyền gia hạn phiếu mượn **{targetTicket.Code}** vì phiếu này không thuộc tài khoản của bạn."
                        };
                    }
                }
                else
                {
                    // Thử tìm theo tên sách đang mượn của chính userId
                    var userTickets = await _db.BorrowTickets.AsNoTracking()
                        .Where(t => t.UserID == userId)
                        .OrderByDescending(t => t.TicketID)
                        .ToListAsync(ct);

                    var userTicketIds = userTickets.Select(t => t.TicketID).ToList();
                    var details = await _db.BorrowDetails.AsNoTracking()
                        .Where(d => userTicketIds.Contains(d.TicketID) && !d.IsReturned)
                        .ToListAsync(ct);
                    var bookIds = details.Select(d => d.BookID).Distinct().ToList();
                    var books = await _db.Books.AsNoTracking()
                        .Where(b => bookIds.Contains(b.BookID))
                        .ToDictionaryAsync(b => b.BookID, ct);

                    string normHint = ChatIntentClassifier.Normalize(hint);
                    var matchedTicketIds = details
                        .Where(d => books.TryGetValue(d.BookID, out var bk) &&
                                    (ChatIntentClassifier.Normalize(bk.Title ?? "").Contains(normHint) ||
                                     ChatIntentClassifier.Normalize(bk.Code).Contains(normHint)))
                        .Select(d => d.TicketID)
                        .Distinct()
                        .ToList();

                    if (matchedTicketIds.Count == 1)
                    {
                        targetTicket = userTickets.First(t => t.TicketID == matchedTicketIds[0]);
                    }
                }
            }

            // 2. Nếu chưa xác định được phiếu cụ thể, kiểm tra danh sách phiếu đang mượn của userId
            if (targetTicket == null)
            {
                var userTickets = await _db.BorrowTickets.AsNoTracking()
                    .Where(t => t.UserID == userId)
                    .OrderByDescending(t => t.TicketID)
                    .ToListAsync(ct);

                var activeTickets = userTickets
                    .Where(t => t.Status != null && (ExtendableStatuses.Contains(t.Status) || t.Status == "Quá hạn"))
                    .ToList();

                if (activeTickets.Count == 0)
                {
                    return new ExtensionOperationResult
                    {
                        Success = false,
                        Message = "Hiện tại bạn không có phiếu mượn nào đang ở trạng thái được phép gia hạn (chỉ gia hạn phiếu **Đang mượn** hoặc **Trả một phần** chưa quá hạn)."
                    };
                }

                if (activeTickets.Count > 1)
                {
                    var ids = activeTickets.Select(t => t.TicketID).ToList();
                    var details = await _db.BorrowDetails.AsNoTracking()
                        .Where(d => ids.Contains(d.TicketID) && !d.IsReturned)
                        .ToListAsync(ct);
                    var bIds = details.Select(d => d.BookID).Distinct().ToList();
                    var books = await _db.Books.AsNoTracking()
                        .Where(b => bIds.Contains(b.BookID))
                        .ToDictionaryAsync(b => b.BookID, b => b.Title ?? $"Sách #{b.BookID}", ct);

                    var lines = new List<string>
                    {
                        $"Bạn hiện có **{activeTickets.Count} phiếu mượn** đang hoạt động. Vui lòng cho biết chính xác **mã phiếu** bạn muốn gia hạn thêm **{days} ngày**:"
                    };

                    foreach (var t in activeTickets)
                    {
                        var titles = details.Where(d => d.TicketID == t.TicketID)
                            .Select(d => books.TryGetValue(d.BookID, out var bn) ? bn : $"Sách #{d.BookID}");
                        bool alreadyExt = (t.Note ?? string.Empty).Contains("[Gia hạn", StringComparison.OrdinalIgnoreCase);
                        string noteTag = alreadyExt ? " *(đã gia hạn 1/1 lần)*" : "";
                        lines.Add($"- Phiếu **`{t.Code}`** | Hạn trả: **{t.DueDate:dd/MM/yyyy}** | Trạng thái: {t.Status}{noteTag} | Sách: {string.Join(", ", titles)}");
                    }
                    lines.Add("\nVí dụ bạn có thể nhắn: *\"Gia hạn phiếu PM0010 thêm 7 ngày\"*.");

                    return new ExtensionOperationResult
                    {
                        Success = false,
                        NeedsTicketSelection = true,
                        Message = string.Join("\n", lines)
                    };
                }

                targetTicket = activeTickets[0];
            }

            // 3. Kiểm tra toàn bộ điều kiện nghiệp vụ gia hạn trên targetTicket
            var validation = await ValidateTicketForExtensionAsync(targetTicket, ct);
            if (!validation.IsValid)
            {
                return new ExtensionOperationResult
                {
                    Success = false,
                    Message = validation.Reason
                };
            }

            DateTime oldDue = targetTicket.DueDate;
            DateTime newDue = oldDue.AddDays(days);

            var pending = new PendingExtensionRequest
            {
                UserId = userId,
                TicketId = targetTicket.TicketID,
                TicketCode = targetTicket.Code,
                BookTitles = validation.BookTitles,
                OldDueDate = oldDue,
                NewDueDate = newDue,
                Days = days
            };

            _cache.Set(PendingCacheKey(userId), pending, TimeSpan.FromMinutes(5));

            string confirmMsg =
                $"Yêu cầu gia hạn phiếu mượn **`{pending.TicketCode}`** đủ điều kiện thực hiện:\n" +
                $"- **Sách chưa trả:** {string.Join(", ", pending.BookTitles)}\n" +
                $"- **Hạn trả hiện tại:** {pending.OldDueDate:dd/MM/yyyy}\n" +
                $"- **Hạn trả dự kiến mới (+{pending.Days} ngày):** **{pending.NewDueDate:dd/MM/yyyy}**\n\n" +
                $"Bạn có chắc chắn muốn xác nhận gia hạn không? Vui lòng trả lời **\"Đồng ý\"** hoặc **\"Xác nhận\"** để hệ thống cập nhật, hoặc **\"Hủy\"** để bỏ qua.";

            return new ExtensionOperationResult
            {
                Success = true,
                NeedsConfirmation = true,
                Pending = pending,
                Message = confirmMsg
            };
        }

        public async Task<ExtensionOperationResult> ConfirmExtensionAsync(
            int userId,
            string? explicitTicketCode = null,
            CancellationToken ct = default)
        {
            if (userId <= 0)
            {
                return new ExtensionOperationResult
                {
                    Success = false,
                    Message = ChatErrorHandler.GetFriendlyMessage(ChatErrorCategory.Unauthenticated)
                };
            }

            if (!_cache.TryGetValue(PendingCacheKey(userId), out PendingExtensionRequest? pending) || pending == null)
            {
                return new ExtensionOperationResult
                {
                    Success = false,
                    Message = "Hiện không có yêu cầu gia hạn nào đang chờ xác nhận (hoặc đã hết hiệu lực). Vui lòng gửi lại yêu cầu gia hạn kèm mã phiếu mượn nhé."
                };
            }

            if (!string.IsNullOrWhiteSpace(explicitTicketCode) &&
                !string.Equals(pending.TicketCode, explicitTicketCode.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new ExtensionOperationResult
                {
                    Success = false,
                    Message = $"Yêu cầu đang chờ xác nhận hiện tại là phiếu **`{pending.TicketCode}`**, không khớp với `{explicitTicketCode}`."
                };
            }

            // Tiêu thụ token xác nhận ngay để chống nhấn xác nhận 2 lần liên tiếp
            _cache.Remove(PendingCacheKey(userId));

            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            try
            {
                var ticket = await _db.BorrowTickets
                    .FirstOrDefaultAsync(t => t.TicketID == pending.TicketId && t.UserID == userId, ct);

                if (ticket == null)
                {
                    await tx.RollbackAsync(ct);
                    return new ExtensionOperationResult
                    {
                        Success = false,
                        Message = $"Không tìm thấy phiếu mượn **{pending.TicketCode}** thuộc tài khoản của bạn."
                    };
                }

                var recheck = await ValidateTicketForExtensionAsync(ticket, ct);
                if (!recheck.IsValid)
                {
                    await tx.RollbackAsync(ct);
                    return new ExtensionOperationResult
                    {
                        Success = false,
                        Message = recheck.Reason
                    };
                }

                DateTime oldDue = ticket.DueDate;
                DateTime newDue = oldDue.AddDays(pending.Days);
                string auditEntry = $"[Gia hạn +{pending.Days} ngày | {DateTime.Now:dd/MM/yyyy HH:mm} | {oldDue:dd/MM/yyyy} -> {newDue:dd/MM/yyyy}]";

                ticket.DueDate = newDue;
                ticket.Note = string.IsNullOrWhiteSpace(ticket.Note)
                    ? auditEntry
                    : $"{ticket.Note.Trim()} | {auditEntry}";

                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);

                _log.LogInformation(
                    "BorrowExtensionService: Đã gia hạn thành công Ticket={Code} UserID={UserId} (+{Days}d: {OldDue:yyyy-MM-dd} -> {NewDue:yyyy-MM-dd})",
                    ticket.Code, userId, pending.Days, oldDue, newDue);

                return new ExtensionOperationResult
                {
                    Success = true,
                    Message =
                        $"Gia hạn phiếu mượn thành công!\n" +
                        $"- **Mã phiếu mượn:** `{ticket.Code}`\n" +
                        $"- **Sách:** {string.Join(", ", recheck.BookTitles)}\n" +
                        $"- **Hạn trả cũ:** {oldDue:dd/MM/yyyy}\n" +
                        $"- **Hạn trả mới:** **{newDue:dd/MM/yyyy}** (+{pending.Days} ngày)\n" +
                        $"- Xem chi tiết tại: [Hồ sơ & Phiếu mượn](/Profile)"
                };
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync(ct);
                _log.LogError(ex, "BorrowExtensionService: Lỗi giao dịch khi gia hạn phiếu {Code} cho UserID={UserId}", pending.TicketCode, userId);
                throw;
            }
        }

        private async Task<(bool IsValid, string Reason, List<string> BookTitles)> ValidateTicketForExtensionAsync(
            tblBorrowTicket ticket,
            CancellationToken ct)
        {
            if (ticket.Status == null || !ExtendableStatuses.Contains(ticket.Status))
            {
                string statusReason = ticket.Status switch
                {
                    "Đã trả" => $"Phiếu **`{ticket.Code}`** đã được hoàn trả nên không thể gia hạn.",
                    "Quá hạn" => $"Phiếu **`{ticket.Code}`** đang ở trạng thái **Quá hạn** nên không thể gia hạn trực tuyến. Vui lòng mang sách tới thư viện để hoàn trả.",
                    "Pending" => $"Phiếu **`{ticket.Code}`** đang chờ thủ thư duyệt, chưa bắt đầu tính hạn trả nên chưa cần gia hạn.",
                    "Chờ duyệt trả" => $"Phiếu **`{ticket.Code}`** đang chờ duyệt trả sách nên không thể gia hạn.",
                    "Từ chối" or "Đã hủy" => $"Phiếu **`{ticket.Code}`** đã ở trạng thái **{ticket.Status}** nên không thể gia hạn.",
                    _ => $"Phiếu **`{ticket.Code}`** đang ở trạng thái **{ticket.Status}** nên không đủ điều kiện gia hạn."
                };
                return (false, statusReason, new List<string>());
            }

            if (ticket.DueDate.Date < DateTime.Today)
            {
                int overdueDays = (DateTime.Today - ticket.DueDate.Date).Days;
                return (false, $"Phiếu **`{ticket.Code}`** đã **quá hạn {overdueDays} ngày** (Hạn trả: {ticket.DueDate:dd/MM/yyyy}) nên không thể gia hạn trực tuyến. Vui lòng hoàn trả sách tại thư viện.", new List<string>());
            }

            if ((ticket.Note ?? string.Empty).Contains("[Gia hạn", StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"Phiếu **`{ticket.Code}`** đã sử dụng hết giới hạn gia hạn trực tuyến (**{MaxExtensionsPerTicket}/{MaxExtensionsPerTicket} lần**).", new List<string>());
            }

            var unreturnedDetails = await _db.BorrowDetails.AsNoTracking()
                .Where(d => d.TicketID == ticket.TicketID && !d.IsReturned)
                .ToListAsync(ct);

            if (unreturnedDetails.Count == 0)
            {
                return (false, $"Tất cả sách trong phiếu **`{ticket.Code}`** đã được trả nên không thể gia hạn.", new List<string>());
            }

            var bookIds = unreturnedDetails.Select(d => d.BookID).Distinct().ToList();
            var books = await _db.Books.AsNoTracking()
                .Where(b => bookIds.Contains(b.BookID))
                .ToListAsync(ct);

            // Kiểm tra sách ngừng lưu hành hoặc có người khác đang chờ duyệt khi hết tồn kho
            foreach (var book in books)
            {
                if (book.IsActive != true)
                {
                    return (false, $"Sách **[{book.Code}] {book.Title}** trong phiếu `{ticket.Code}` đã ngừng lưu hành nên không thể gia hạn.", new List<string>());
                }

                if (book.AvailableQuantity <= 0)
                {
                    bool hasOtherPending = await (
                        from d in _db.BorrowDetails.AsNoTracking()
                        join t in _db.BorrowTickets.AsNoTracking() on d.TicketID equals t.TicketID
                        where d.BookID == book.BookID && !d.IsReturned && t.Status == "Pending" && t.UserID != ticket.UserID
                        select d.DetailID
                    ).AnyAsync(ct);

                    if (hasOtherPending)
                    {
                        return (false, $"Sách **[{book.Code}] {book.Title}** hiện đã hết bản trên kệ và đang có bạn đọc khác chờ mượn nên không thể gia hạn.", new List<string>());
                    }
                }
            }

            var titles = unreturnedDetails
                .Select(d =>
                {
                    var b = books.FirstOrDefault(x => x.BookID == d.BookID);
                    return b != null ? $"[{b.Code}] {b.Title}" : $"Sách #{d.BookID}";
                })
                .ToList();

            return (true, string.Empty, titles);
        }
    }
}
