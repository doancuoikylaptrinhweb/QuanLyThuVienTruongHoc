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
        public DateTime? OldDueDate { get; init; }
        public DateTime? NewDueDate { get; init; }
    }

    /// <summary>
    /// Dịch vụ quản lý gia hạn phiếu mượn thống nhất:
    /// - Online (Độc giả / Chatbot): tối đa 1 lần / phiếu, thêm 1–7 ngày.
    /// - Admin (Thủ công): cho phép gia hạn toàn bộ phiếu hoặc từng cuốn kể cả khi đã hết lượt Online 1/1;
    ///   không reset lượt Online, lưu lịch sử đầy đủ vào tblBorrowExtension và gửi thông báo cho độc giả.
    /// </summary>
    public class BorrowExtensionService
    {
        public const int MaxExtensionsPerTicket = 1;
        public const int MaxExtensionDays = 7;
        public const int MaxAdminExtensionDays = 30;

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
            if (userId > 0) _cache.Remove(PendingCacheKey(userId));
        }

        public async Task<int> GetOnlineExtensionCountAsync(tblBorrowTicket ticket, CancellationToken ct = default)
        {
            int tableCount = await _db.BorrowExtensions.AsNoTracking()
                .CountAsync(e => e.TicketID == ticket.TicketID && e.ExtensionType == "Online", ct);

            if (tableCount > 0) return tableCount;

            // Tương thích ngược với các bản ghi gia hạn Online cũ lưu trong Note
            bool hasLegacyOnlineMarker = (ticket.Note ?? string.Empty).Contains("[Gia hạn", StringComparison.OrdinalIgnoreCase);
            return hasLegacyOnlineMarker ? 1 : 0;
        }

        // =====================================================================
        // 1. LUỒNG ONLINE (ĐỘC GIẢ QUA CHATBOT)
        // =====================================================================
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

                    var onlineCounts = await _db.BorrowExtensions.AsNoTracking()
                        .Where(e => ids.Contains(e.TicketID) && e.ExtensionType == "Online")
                        .GroupBy(e => e.TicketID)
                        .Select(g => new { TicketID = g.Key, Count = g.Count() })
                        .ToDictionaryAsync(x => x.TicketID, x => x.Count, ct);

                    var lines = new List<string>
                    {
                        $"Bạn hiện có **{activeTickets.Count} phiếu mượn** đang hoạt động. Vui lòng cho biết chính xác **mã phiếu** bạn muốn gia hạn thêm **{days} ngày**:"
                    };

                    foreach (var t in activeTickets)
                    {
                        var tDetails = details.Where(d => d.TicketID == t.TicketID).ToList();
                        var titles = tDetails.Select(d => books.TryGetValue(d.BookID, out var bn) ? bn : $"Sách #{d.BookID}");
                        DateTime latestDue = tDetails.Count > 0 ? tDetails.Max(d => d.DueDate ?? t.DueDate) : t.DueDate;
                        int usedOnline = onlineCounts.GetValueOrDefault(t.TicketID, 0);
                        if (usedOnline == 0 && (t.Note ?? string.Empty).Contains("[Gia hạn", StringComparison.OrdinalIgnoreCase))
                            usedOnline = 1;
                        string noteTag = usedOnline >= MaxExtensionsPerTicket ? " *(đã gia hạn 1/1 lần)*" : "";
                        lines.Add($"- Phiếu **`{t.Code}`** | Hạn trả: **{latestDue:dd/MM/yyyy}** | Trạng thái: {t.Status}{noteTag} | Sách: {string.Join(", ", titles)}");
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

            var validation = await ValidateTicketForExtensionAsync(targetTicket, isAdmin: false, ct);
            if (!validation.IsValid)
            {
                return new ExtensionOperationResult { Success = false, Message = validation.Reason };
            }

            DateTime oldDue = validation.EffectiveTicketDueDate;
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

            return new ExtensionOperationResult
            {
                Success = true,
                NeedsConfirmation = true,
                Pending = pending,
                Message =
                    $"Yêu cầu gia hạn phiếu mượn **`{pending.TicketCode}`** đủ điều kiện thực hiện:\n" +
                    $"- **Sách chưa trả:** {string.Join(", ", pending.BookTitles)}\n" +
                    $"- **Hạn trả hiện tại:** {pending.OldDueDate:dd/MM/yyyy}\n" +
                    $"- **Hạn trả dự kiến mới (+{pending.Days} ngày):** **{pending.NewDueDate:dd/MM/yyyy}**\n\n" +
                    $"Bạn có chắc chắn muốn xác nhận gia hạn không? Vui lòng trả lời **\"Đồng ý\"** hoặc **\"Xác nhận\"** để hệ thống cập nhật, hoặc **\"Hủy\"** để bỏ qua."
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

                var recheck = await ValidateTicketForExtensionAsync(ticket, isAdmin: false, ct);
                if (!recheck.IsValid)
                {
                    await tx.RollbackAsync(ct);
                    return new ExtensionOperationResult { Success = false, Message = recheck.Reason };
                }

                DateTime oldDue = recheck.EffectiveTicketDueDate;
                DateTime newDue = oldDue.AddDays(pending.Days);

                ticket.DueDate = newDue;
                var unreturned = await _db.BorrowDetails
                    .Where(d => d.TicketID == ticket.TicketID && !d.IsReturned)
                    .ToListAsync(ct);
                foreach (var d in unreturned)
                {
                    d.DueDate = (d.DueDate ?? oldDue).AddDays(pending.Days);
                }

                string auditEntry = $"[Gia hạn +{pending.Days} ngày | {DateTime.Now:dd/MM/yyyy HH:mm} | {oldDue:dd/MM/yyyy} -> {newDue:dd/MM/yyyy}]";
                ticket.Note = string.IsNullOrWhiteSpace(ticket.Note)
                    ? auditEntry
                    : $"{ticket.Note.Trim()} | {auditEntry}";

                var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserID == userId, ct);
                _db.BorrowExtensions.Add(new tblBorrowExtension
                {
                    TicketID = ticket.TicketID,
                    DetailID = null,
                    BookID = null,
                    ExtensionType = "Online",
                    OldDueDate = oldDue,
                    NewDueDate = newDue,
                    DaysAdded = pending.Days,
                    PerformedByUserID = userId,
                    PerformedByName = user?.FullName ?? user?.UserName ?? $"Độc giả #{userId}",
                    Reason = "Gia hạn trực tuyến qua Chatbot AI",
                    CreatedDate = DateTime.Now
                });

                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);

                _log.LogInformation(
                    "BorrowExtensionService[Online]: Ticket={Code} UserID={UserId} (+{Days}d: {OldDue:yyyy-MM-dd} -> {NewDue:yyyy-MM-dd})",
                    ticket.Code, userId, pending.Days, oldDue, newDue);

                return new ExtensionOperationResult
                {
                    Success = true,
                    OldDueDate = oldDue,
                    NewDueDate = newDue,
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
                _log.LogError(ex, "BorrowExtensionService[Online]: Lỗi khi gia hạn phiếu {Code}", pending.TicketCode);
                throw;
            }
        }

        // =====================================================================
        // 2. LUỒNG THỦ CÔNG (ADMIN / THỦ THƯ)
        // =====================================================================
        public async Task<ExtensionOperationResult> AdminExtendTicketAsync(
            int ticketId,
            int days,
            string? reason,
            int adminUserId,
            string adminName,
            CancellationToken ct = default)
        {
            if (days < 1 || days > MaxAdminExtensionDays)
            {
                return new ExtensionOperationResult
                {
                    Success = false,
                    Message = $"Số ngày gia hạn thủ công phải từ 1 đến {MaxAdminExtensionDays} ngày."
                };
            }

            string dedupKey = $"admin_ext_t_{ticketId}_{days}";
            if (_cache.TryGetValue(dedupKey, out bool _))
            {
                return new ExtensionOperationResult
                {
                    Success = false,
                    Message = "Yêu cầu gia hạn cho phiếu này vừa được xử lý. Vui lòng đợi vài giây trước khi thao tác lại."
                };
            }
            _cache.Set(dedupKey, true, TimeSpan.FromSeconds(5));

            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            try
            {
                var ticket = await _db.BorrowTickets.FirstOrDefaultAsync(t => t.TicketID == ticketId, ct);
                if (ticket == null)
                {
                    await tx.RollbackAsync(ct);
                    return new ExtensionOperationResult { Success = false, Message = "Không tìm thấy phiếu mượn yêu cầu." };
                }

                var check = await ValidateTicketForExtensionAsync(ticket, isAdmin: true, ct);
                if (!check.IsValid)
                {
                    await tx.RollbackAsync(ct);
                    return new ExtensionOperationResult { Success = false, Message = check.Reason };
                }

                var unreturned = await _db.BorrowDetails
                    .Where(d => d.TicketID == ticket.TicketID && !d.IsReturned)
                    .ToListAsync(ct);

                DateTime oldDue = check.EffectiveTicketDueDate;
                DateTime newDue = oldDue.AddDays(days);

                ticket.DueDate = newDue;
                foreach (var d in unreturned)
                {
                    DateTime itemOld = d.DueDate ?? oldDue;
                    d.DueDate = itemOld.AddDays(days);
                }

                string cleanReason = string.IsNullOrWhiteSpace(reason)
                    ? "Admin hỗ trợ gia hạn thủ công"
                    : reason.Trim();
                if (cleanReason.Length > 500) cleanReason = cleanReason[..500];

                _db.BorrowExtensions.Add(new tblBorrowExtension
                {
                    TicketID = ticket.TicketID,
                    DetailID = null,
                    BookID = null,
                    ExtensionType = "Admin",
                    OldDueDate = oldDue,
                    NewDueDate = newDue,
                    DaysAdded = days,
                    PerformedByUserID = adminUserId > 0 ? adminUserId : null,
                    PerformedByName = adminName,
                    Reason = cleanReason,
                    CreatedDate = DateTime.Now
                });

                string bookListStr = string.Join(", ", check.BookTitles);
                _db.ReaderNotifications.Add(new tblReaderNotification
                {
                    UserID = ticket.UserID,
                    TicketID = ticket.TicketID,
                    TicketCode = ticket.Code,
                    BookTitles = bookListStr.Length > 1000 ? bookListStr[..1000] : bookListStr,
                    OverdueDays = 0,
                    DueDate = newDue,
                    SeverityLevel = "Thông báo",
                    Title = $"Gia hạn phiếu mượn {ticket.Code} thành công",
                    Message = $"Phiếu mượn {ticket.Code} của bạn đã được quản trị viên gia hạn thành công.\n" +
                              $"Sách: {bookListStr}\n" +
                              $"Hạn trả cũ: {oldDue:dd/MM/yyyy}\n" +
                              $"Hạn trả mới: {newDue:dd/MM/yyyy}\n" +
                              $"Số ngày gia hạn: {days} ngày.",
                    IsRead = false,
                    CreatedDate = DateTime.Now,
                    CreatedBy = adminName
                });

                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);

                _log.LogInformation(
                    "BorrowExtensionService[Admin]: Ticket={Code} Admin={Admin} (+{Days}d: {OldDue:yyyy-MM-dd} -> {NewDue:yyyy-MM-dd})",
                    ticket.Code, adminName, days, oldDue, newDue);

                return new ExtensionOperationResult
                {
                    Success = true,
                    OldDueDate = oldDue,
                    NewDueDate = newDue,
                    Message = $"Đã gia hạn thủ công phiếu [{ticket.Code}] thêm {days} ngày! Hạn trả: {oldDue:dd/MM/yyyy} → {newDue:dd/MM/yyyy}."
                };
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync(ct);
                _log.LogError(ex, "BorrowExtensionService[Admin]: Lỗi gia hạn phiếu TicketID={TicketId}", ticketId);
                throw;
            }
        }

        public async Task<ExtensionOperationResult> AdminExtendBookItemAsync(
            int detailId,
            int days,
            string? reason,
            int adminUserId,
            string adminName,
            CancellationToken ct = default)
        {
            if (days < 1 || days > MaxAdminExtensionDays)
            {
                return new ExtensionOperationResult
                {
                    Success = false,
                    Message = $"Số ngày gia hạn thủ công phải từ 1 đến {MaxAdminExtensionDays} ngày."
                };
            }

            string dedupKey = $"admin_ext_d_{detailId}_{days}";
            if (_cache.TryGetValue(dedupKey, out bool _))
            {
                return new ExtensionOperationResult
                {
                    Success = false,
                    Message = "Yêu cầu gia hạn cho cuốn sách này vừa được xử lý. Vui lòng đợi vài giây trước khi thao tác lại."
                };
            }
            _cache.Set(dedupKey, true, TimeSpan.FromSeconds(5));

            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            try
            {
                var detail = await _db.BorrowDetails.FirstOrDefaultAsync(d => d.DetailID == detailId, ct);
                if (detail == null)
                {
                    await tx.RollbackAsync(ct);
                    return new ExtensionOperationResult { Success = false, Message = "Không tìm thấy chi tiết cuốn sách trong phiếu mượn." };
                }

                if (detail.IsReturned)
                {
                    await tx.RollbackAsync(ct);
                    return new ExtensionOperationResult { Success = false, Message = "Cuốn sách này đã được hoàn trả nên không thể gia hạn." };
                }

                var ticket = await _db.BorrowTickets.FirstOrDefaultAsync(t => t.TicketID == detail.TicketID, ct);
                if (ticket == null)
                {
                    await tx.RollbackAsync(ct);
                    return new ExtensionOperationResult { Success = false, Message = "Không tìm thấy phiếu mượn chứa cuốn sách này." };
                }

                if (ticket.Status == null || !ExtendableStatuses.Contains(ticket.Status))
                {
                    await tx.RollbackAsync(ct);
                    return new ExtensionOperationResult
                    {
                        Success = false,
                        Message = $"Phiếu [{ticket.Code}] đang ở trạng thái '{ticket.Status}' nên không thể gia hạn."
                    };
                }

                DateTime oldDue = detail.DueDate ?? ticket.DueDate;
                if (oldDue.Date < DateTime.Today)
                {
                    int overdueDays = (DateTime.Today - oldDue.Date).Days;
                    await tx.RollbackAsync(ct);
                    return new ExtensionOperationResult
                    {
                        Success = false,
                        Message = $"Cuốn sách đã quá hạn {overdueDays} ngày (Hạn trả: {oldDue:dd/MM/yyyy}). Vui lòng xử lý tình trạng quá hạn trước khi gia hạn."
                    };
                }

                var book = await _db.Books.AsNoTracking().FirstOrDefaultAsync(b => b.BookID == detail.BookID, ct);
                if (book != null && book.IsActive != true)
                {
                    await tx.RollbackAsync(ct);
                    return new ExtensionOperationResult
                    {
                        Success = false,
                        Message = $"Sách [{book.Code}] {book.Title} đã ngừng lưu hành nên không thể gia hạn."
                    };
                }

                if (book != null && book.AvailableQuantity <= 0)
                {
                    bool hasOtherPending = await (
                        from d in _db.BorrowDetails.AsNoTracking()
                        join t in _db.BorrowTickets.AsNoTracking() on d.TicketID equals t.TicketID
                        where d.BookID == book.BookID && !d.IsReturned && t.Status == "Pending" && t.UserID != ticket.UserID
                        select d.DetailID
                    ).AnyAsync(ct);

                    if (hasOtherPending)
                    {
                        await tx.RollbackAsync(ct);
                        return new ExtensionOperationResult
                        {
                            Success = false,
                            Message = $"Sách [{book.Code}] {book.Title} hiện đã hết trên kệ và đang có bạn đọc khác chờ mượn nên không thể gia hạn."
                        };
                    }
                }

                DateTime newDue = oldDue.AddDays(days);
                detail.DueDate = newDue;

                // Nếu đây là cuốn duy nhất chưa trả thì đồng bộ luôn DueDate của phiếu
                int unreturnedCount = await _db.BorrowDetails
                    .CountAsync(d => d.TicketID == ticket.TicketID && !d.IsReturned, ct);
                if (unreturnedCount == 1)
                {
                    ticket.DueDate = newDue;
                }

                string cleanReason = string.IsNullOrWhiteSpace(reason)
                    ? "Admin hỗ trợ gia hạn thủ công"
                    : reason.Trim();
                if (cleanReason.Length > 500) cleanReason = cleanReason[..500];

                string bookLabel = book != null ? $"[{book.Code}] {book.Title}" : $"Sách #{detail.BookID}";

                _db.BorrowExtensions.Add(new tblBorrowExtension
                {
                    TicketID = ticket.TicketID,
                    DetailID = detail.DetailID,
                    BookID = detail.BookID,
                    ExtensionType = "Admin",
                    OldDueDate = oldDue,
                    NewDueDate = newDue,
                    DaysAdded = days,
                    PerformedByUserID = adminUserId > 0 ? adminUserId : null,
                    PerformedByName = adminName,
                    Reason = cleanReason,
                    CreatedDate = DateTime.Now
                });

                _db.ReaderNotifications.Add(new tblReaderNotification
                {
                    UserID = ticket.UserID,
                    TicketID = ticket.TicketID,
                    TicketCode = ticket.Code,
                    BookTitles = bookLabel,
                    OverdueDays = 0,
                    DueDate = newDue,
                    SeverityLevel = "Thông báo",
                    Title = $"Gia hạn sách trong phiếu {ticket.Code} thành công",
                    Message = $"Phiếu mượn {ticket.Code} của bạn đã được quản trị viên gia hạn thành công.\n" +
                              $"Sách: {bookLabel}\n" +
                              $"Hạn trả cũ: {oldDue:dd/MM/yyyy}\n" +
                              $"Hạn trả mới: {newDue:dd/MM/yyyy}\n" +
                              $"Số ngày gia hạn: {days} ngày.",
                    IsRead = false,
                    CreatedDate = DateTime.Now,
                    CreatedBy = adminName
                });

                await _db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);

                _log.LogInformation(
                    "BorrowExtensionService[Admin]: Ticket={Code} DetailID={DetailId} Admin={Admin} (+{Days}d: {OldDue:yyyy-MM-dd} -> {NewDue:yyyy-MM-dd})",
                    ticket.Code, detailId, adminName, days, oldDue, newDue);

                return new ExtensionOperationResult
                {
                    Success = true,
                    OldDueDate = oldDue,
                    NewDueDate = newDue,
                    Message = $"Đã gia hạn thủ công sách {bookLabel} trong phiếu [{ticket.Code}] thêm {days} ngày! Hạn trả: {oldDue:dd/MM/yyyy} → {newDue:dd/MM/yyyy}."
                };
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync(ct);
                _log.LogError(ex, "BorrowExtensionService[Admin]: Lỗi gia hạn chi tiết DetailID={DetailId}", detailId);
                throw;
            }
        }

        // =====================================================================
        // 3. KIỂM TRA ĐIỀU KIỆN DÙNG CHUNG
        // =====================================================================
        private async Task<(bool IsValid, string Reason, List<string> BookTitles, DateTime EffectiveTicketDueDate)>
            ValidateTicketForExtensionAsync(tblBorrowTicket ticket, bool isAdmin, CancellationToken ct)
        {
            if (ticket.Status == null || !ExtendableStatuses.Contains(ticket.Status))
            {
                string statusReason = ticket.Status switch
                {
                    "Đã trả" => $"Phiếu **`{ticket.Code}`** đã được hoàn trả nên không thể gia hạn.",
                    "Quá hạn" => $"Phiếu **`{ticket.Code}`** đang ở trạng thái **Quá hạn** nên không thể gia hạn. Vui lòng xử lý tình trạng quá hạn trước.",
                    "Pending" => $"Phiếu **`{ticket.Code}`** đang chờ thủ thư duyệt, chưa bắt đầu tính hạn trả nên chưa cần gia hạn.",
                    "Chờ duyệt trả" => $"Phiếu **`{ticket.Code}`** đang chờ duyệt trả sách nên không thể gia hạn.",
                    "Từ chối" or "Đã hủy" => $"Phiếu **`{ticket.Code}`** đã ở trạng thái **{ticket.Status}** nên không thể gia hạn.",
                    _ => $"Phiếu **`{ticket.Code}`** đang ở trạng thái **{ticket.Status}** nên không đủ điều kiện gia hạn."
                };
                return (false, statusReason, new List<string>(), ticket.DueDate);
            }

            if (!isAdmin)
            {
                int onlineCount = await GetOnlineExtensionCountAsync(ticket, ct);
                if (onlineCount >= MaxExtensionsPerTicket)
                {
                    return (false, $"Phiếu **`{ticket.Code}`** đã sử dụng hết giới hạn gia hạn trực tuyến (**{MaxExtensionsPerTicket}/{MaxExtensionsPerTicket} lần**).", new List<string>(), ticket.DueDate);
                }
            }

            var unreturnedDetails = await _db.BorrowDetails.AsNoTracking()
                .Where(d => d.TicketID == ticket.TicketID && !d.IsReturned)
                .ToListAsync(ct);

            if (unreturnedDetails.Count == 0)
            {
                return (false, $"Tất cả sách trong phiếu **`{ticket.Code}`** đã được trả nên không thể gia hạn.", new List<string>(), ticket.DueDate);
            }

            DateTime effectiveDue = unreturnedDetails.Min(d => d.DueDate ?? ticket.DueDate);
            if (effectiveDue.Date < DateTime.Today)
            {
                int overdueDays = (DateTime.Today - effectiveDue.Date).Days;
                return (false, $"Phiếu **`{ticket.Code}`** có sách đã **quá hạn {overdueDays} ngày** (Hạn trả: {effectiveDue:dd/MM/yyyy}). Vui lòng xử lý tình trạng quá hạn trước khi gia hạn.", new List<string>(), effectiveDue);
            }

            var bookIds = unreturnedDetails.Select(d => d.BookID).Distinct().ToList();
            var books = await _db.Books.AsNoTracking()
                .Where(b => bookIds.Contains(b.BookID))
                .ToListAsync(ct);

            foreach (var book in books)
            {
                if (book.IsActive != true)
                {
                    return (false, $"Sách **[{book.Code}] {book.Title}** trong phiếu `{ticket.Code}` đã ngừng lưu hành nên không thể gia hạn.", new List<string>(), effectiveDue);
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
                        return (false, $"Sách **[{book.Code}] {book.Title}** hiện đã hết bản trên kệ và đang có bạn đọc khác chờ mượn nên không thể gia hạn.", new List<string>(), effectiveDue);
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

            DateTime maxDue = unreturnedDetails.Max(d => d.DueDate ?? ticket.DueDate);
            return (true, string.Empty, titles, maxDue);
        }
    }
}
