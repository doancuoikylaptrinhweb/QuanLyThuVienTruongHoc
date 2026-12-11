using LibraryManagement.Models;
using Microsoft.EntityFrameworkCore;

namespace LibraryManagement.Services
{
    public static class StaffNotificationService
    {
        public const string CategoryBorrow = "Borrow";
        public const string CategoryBook = "Book";
        public const string CategorySystem = "System";

        public const string TypeBorrowRequest = "borrow-request";
        public const string TypeBorrowApproved = "borrow-approved";
        public const string TypeBorrowRejected = "borrow-rejected";
        public const string TypeCounterTicket = "counter-ticket";
        public const string TypeDueSoon = "due-soon";
        public const string TypeOverdue = "overdue";
        public const string TypeReturnRequest = "return-request";
        public const string TypeReturnConfirmed = "return-confirmed";
        public const string TypeTicketCompleted = "ticket-completed";
        public const string TypeLowStock = "low-stock";
        public const string TypeOutOfStock = "out-of-stock";
        public const string TypeBookNew = "book-new";
        public const string TypeBookDiscontinued = "book-discontinued";
        public const string TypeAbnormalStock = "abnormal-stock";
        public const string TypeBackupSuccess = "backup-success";
        public const string TypeBackupFailure = "backup-failure";

        public const int LowStockMax = 2;
        public const int DueSoonDays = 3;

        private static readonly object SyncGate = new();
        private static DateTime _lastDerivedSyncUtc = DateTime.MinValue;

        public static void SyncDerivedState(DataContext context, bool force = false)
        {
            if (!force && DateTime.UtcNow - _lastDerivedSyncUtc < TimeSpan.FromSeconds(45))
            {
                return;
            }

            lock (SyncGate)
            {
                if (!force && DateTime.UtcNow - _lastDerivedSyncUtc < TimeSpan.FromSeconds(45))
                {
                    return;
                }

                try
                {
                    OverdueWarningService.SyncOverdueWarnings(context);
                    var recipients = LoadRecipients(context);
                    SyncOverdueNotifications(context, recipients);
                    SyncDueSoonNotifications(context, recipients);
                    SyncStockNotifications(context, recipients);
                    context.SaveChanges();
                    _lastDerivedSyncUtc = DateTime.UtcNow;
                }
                catch
                {
                    DetachStaffChanges(context);
                }
            }
        }

        public static void NotifyBorrowRequest(DataContext context, tblBorrowTicket ticket)
        {
            string reader = ReaderName(context, ticket.UserID);
            Publish(context, new Notice(
                CategoryBorrow,
                TypeBorrowRequest,
                $"borrow-request:{ticket.TicketID}",
                $"Yêu cầu mượn mới {ticket.Code}",
                $"{reader} gửi yêu cầu mượn sách, mã phiếu {ticket.Code}.",
                ticket.TicketID,
                "/Admin/Borrow/PendingRequests",
                false));
        }

        public static void NotifyBorrowApproved(DataContext context, tblBorrowTicket ticket)
        {
            string reader = ReaderName(context, ticket.UserID);
            Publish(context, new Notice(
                CategoryBorrow,
                TypeBorrowApproved,
                $"borrow-approved:{ticket.TicketID}",
                $"Đã duyệt yêu cầu {ticket.Code}",
                $"Yêu cầu mượn {ticket.Code} của {reader} đã được duyệt.",
                ticket.TicketID,
                DetailUrl(ticket.TicketID),
                false));
        }

        public static void NotifyBorrowRejected(DataContext context, tblBorrowTicket ticket)
        {
            string reader = ReaderName(context, ticket.UserID);
            Publish(context, new Notice(
                CategoryBorrow,
                TypeBorrowRejected,
                $"borrow-rejected:{ticket.TicketID}",
                $"Từ chối yêu cầu {ticket.Code}",
                $"Yêu cầu mượn {ticket.Code} của {reader} đã bị từ chối.",
                ticket.TicketID,
                DetailUrl(ticket.TicketID),
                false));
        }

        public static void NotifyCounterTicket(DataContext context, tblBorrowTicket ticket)
        {
            string reader = ReaderName(context, ticket.UserID);
            Publish(context, new Notice(
                CategoryBorrow,
                TypeCounterTicket,
                $"counter-ticket:{ticket.TicketID}",
                $"Phiếu mượn tại quầy {ticket.Code}",
                $"Đã lập phiếu mượn tại quầy {ticket.Code} cho {reader}.",
                ticket.TicketID,
                DetailUrl(ticket.TicketID),
                false));
        }

        public static void NotifyReturnRequested(DataContext context, tblBorrowTicket ticket)
        {
            string reader = ReaderName(context, ticket.UserID);
            Publish(context, new Notice(
                CategoryBorrow,
                TypeReturnRequest,
                $"return-request:{ticket.TicketID}",
                $"Yêu cầu trả sách {ticket.Code}",
                $"{reader} gửi yêu cầu trả phiếu {ticket.Code}.",
                ticket.TicketID,
                "/Admin/Borrow/PendingRequests",
                false));
        }

        public static void NotifyReturnConfirmed(DataContext context, tblBorrowTicket ticket)
        {
            string reader = ReaderName(context, ticket.UserID);
            Publish(context, new Notice(
                CategoryBorrow,
                TypeReturnConfirmed,
                $"return-confirmed:{ticket.TicketID}",
                $"Đã xác nhận trả {ticket.Code}",
                $"Thủ thư đã xác nhận trả sách cho phiếu {ticket.Code} của {reader}.",
                ticket.TicketID,
                DetailUrl(ticket.TicketID),
                false));
        }

        public static void NotifyTicketCompleted(DataContext context, tblBorrowTicket ticket)
        {
            string reader = ReaderName(context, ticket.UserID);
            Publish(context, new Notice(
                CategoryBorrow,
                TypeTicketCompleted,
                $"ticket-completed:{ticket.TicketID}",
                $"Phiếu {ticket.Code} đã hoàn tất",
                $"Phiếu mượn {ticket.Code} của {reader} đã trả đủ sách và hoàn tất.",
                ticket.TicketID,
                DetailUrl(ticket.TicketID),
                false));
        }

        public static void NotifyBookAdded(DataContext context, tblBook book)
        {
            Publish(context, new Notice(
                CategoryBook,
                TypeBookNew,
                $"book-new:{book.BookID}",
                $"Sách mới {book.Code}",
                $"Đã thêm sách [{book.Code}] {book.Title}. Tồn kho: {book.Quantity}.",
                book.BookID,
                BookUrl(book.BookID),
                false));
        }

        public static void NotifyBookDiscontinued(DataContext context, tblBook book)
        {
            Publish(context, new Notice(
                CategoryBook,
                TypeBookDiscontinued,
                $"book-discontinued:{book.BookID}",
                $"Ngừng lưu hành {book.Code}",
                $"Sách [{book.Code}] {book.Title} đã ngừng lưu hành.",
                book.BookID,
                BookUrl(book.BookID),
                false));
        }

        public static void CloseBookDiscontinued(DataContext context, tblBook book)
        {
            try
            {
                CloseExisting(
                    context,
                    $"book-discontinued:{book.BookID}",
                    $"Sách {book.Code} lưu hành trở lại",
                    $"Sách [{book.Code}] {book.Title} đã được bật lưu hành trở lại.");
                context.SaveChanges();
            }
            catch
            {
                DetachStaffChanges(context);
            }
        }

        public static void CloseBookAlerts(DataContext context, long bookId)
        {
            try
            {
                CloseExisting(context, $"low-stock:{bookId}", "Đã đóng cảnh báo sắp hết", "Cảnh báo tồn kho của đầu sách này đã được đóng.");
                CloseExisting(context, $"out-of-stock:{bookId}", "Đã đóng cảnh báo hết hàng", "Cảnh báo hết hàng của đầu sách này đã được đóng.");
                CloseExisting(context, $"abnormal-stock:{bookId}", "Đã đóng cảnh báo tồn kho", "Cảnh báo biến động tồn kho của đầu sách này đã được đóng.");
                CloseExisting(context, $"book-discontinued:{bookId}", "Đã đóng thông báo ngừng lưu hành", "Thông báo ngừng lưu hành của đầu sách này đã được đóng.");
                context.SaveChanges();
            }
            catch
            {
                DetachStaffChanges(context);
            }
        }

        public static void NotifyBackupSuccess(DataContext context, DateTime when, string fileName)
        {
            string stamp = when.ToString("yyyyMMddHHmmss");
            Publish(context, new Notice(
                CategorySystem,
                TypeBackupSuccess,
                $"backup-success:{stamp}",
                "Sao lưu CSDL thành công",
                $"Sao lưu cơ sở dữ liệu thành công lúc {when:dd/MM/yyyy HH:mm}. Tệp: {Path.GetFileName(fileName)}.",
                null,
                "/Admin/Notification",
                false));
        }

        public static void NotifyBackupFailure(DataContext context, DateTime when, string reason)
        {
            string stamp = when.ToString("yyyyMMddHHmmss");
            string detail = Trim(string.IsNullOrWhiteSpace(reason) ? "Không rõ nguyên nhân." : reason, 900);
            Publish(context, new Notice(
                CategorySystem,
                TypeBackupFailure,
                $"backup-failure:{stamp}",
                "Sao lưu CSDL thất bại",
                $"Sao lưu cơ sở dữ liệu thất bại lúc {when:dd/MM/yyyy HH:mm}. {detail}",
                null,
                "/Admin/Notification",
                false));
        }

        public static bool IsKnownCategory(string? category)
        {
            return category == CategoryBorrow || category == CategoryBook || category == CategorySystem;
        }

        public static bool IsSafeActionUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return false;
            }

            if (!url.StartsWith('/'))
            {
                return false;
            }

            if (url.StartsWith("//", StringComparison.Ordinal) || url.StartsWith("/\\", StringComparison.Ordinal))
            {
                return false;
            }

            return !url.Contains("://", StringComparison.Ordinal);
        }

        public static string ToRelativeTime(DateTime createdAt)
        {
            TimeSpan span = DateTime.Now - createdAt;
            if (span.TotalSeconds < 60) return "Vừa xong";
            if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes} phút trước";
            if (span.TotalHours < 24) return $"{(int)span.TotalHours} giờ trước";
            if (span.TotalDays < 7) return $"{(int)span.TotalDays} ngày trước";
            return createdAt.ToString("dd/MM/yyyy HH:mm");
        }

        public static string IconClass(string? notificationType)
        {
            return notificationType switch
            {
                TypeBorrowRequest => "bi-inbox",
                TypeBorrowApproved => "bi-check-circle",
                TypeCounterTicket => "bi-journal-plus",
                TypeDueSoon => "bi-clock",
                TypeOverdue => "bi-exclamation-circle",
                TypeReturnRequest => "bi-arrow-return-left",
                TypeReturnConfirmed => "bi-clipboard-check",
                TypeTicketCompleted => "bi-check2-all",
                TypeLowStock => "bi-box-seam",
                TypeOutOfStock => "bi-box",
                TypeBookNew => "bi-book",
                TypeBookDiscontinued => "bi-slash-circle",
                TypeAbnormalStock => "bi-exclamation-triangle",
                TypeBackupSuccess => "bi-database-check",
                TypeBackupFailure => "bi-database-x",
                TypeBorrowRejected => "bi-x-circle",
                _ => "bi-bell"
            };
        }

        private static void SyncOverdueNotifications(DataContext context, RecipientCache recipients)
        {
            var warnings = context.OverdueWarnings.AsNoTracking().ToList();
            var active = warnings.Where(w => w.WarningStatus != OverdueWarningService.StatusReturned).ToList();
            var ticketIds = warnings.Select(w => w.TicketID).Distinct().ToList();
            var tickets = context.BorrowTickets.AsNoTracking()
                .Where(t => ticketIds.Contains(t.TicketID))
                .ToDictionary(t => t.TicketID);
            var readerIds = tickets.Values.Select(t => t.UserID).Distinct().ToList();
            var readers = context.Users.AsNoTracking()
                .Where(u => readerIds.Contains(u.UserID))
                .ToDictionary(u => u.UserID);

            var activeIds = new HashSet<int>();
            foreach (var warning in active)
            {
                activeIds.Add(warning.TicketID);
                tickets.TryGetValue(warning.TicketID, out var ticket);
                string code = ticket?.Code ?? $"PM{warning.TicketID:D4}";
                string reader = ticket != null && readers.TryGetValue(ticket.UserID, out var user)
                    ? DisplayReader(user)
                    : $"Độc giả #{warning.UserID}";
                string due = ticket != null ? ticket.DueDate.ToString("dd/MM/yyyy") : "không rõ";
                string titles = string.IsNullOrWhiteSpace(warning.BookTitles) ? "tài liệu thư viện" : warning.BookTitles;
                Upsert(context, recipients, new Notice(
                    CategoryBorrow,
                    TypeOverdue,
                    $"overdue:{warning.TicketID}",
                    $"Phiếu {code} quá hạn {warning.OverdueDays} ngày",
                    $"Phiếu {code} của {reader} quá hạn {warning.OverdueDays} ngày, hạn trả {due}. Còn {warning.OverdueBookCount} cuốn chưa trả: {titles}.",
                    warning.TicketID,
                    DetailUrl(warning.TicketID),
                    false));
                CloseExisting(
                    context,
                    $"due-soon:{warning.TicketID}",
                    $"Phiếu {code} đã quá hạn",
                    $"Phiếu {code} đã chuyển từ sắp đến hạn sang quá hạn.");
            }

            foreach (var warning in warnings.Where(w => !activeIds.Contains(w.TicketID)))
            {
                tickets.TryGetValue(warning.TicketID, out var ticket);
                string code = ticket?.Code ?? $"PM{warning.TicketID:D4}";
                string reader = ticket != null && readers.TryGetValue(ticket.UserID, out var user)
                    ? DisplayReader(user)
                    : $"Độc giả #{warning.UserID}";
                CloseExisting(
                    context,
                    $"overdue:{warning.TicketID}",
                    $"Phiếu {code} đã hết quá hạn",
                    $"Phiếu {code} của {reader} không còn sách quá hạn chưa trả. Lịch sử thông báo được giữ lại.");
            }
        }

        private static void SyncDueSoonNotifications(DataContext context, RecipientCache recipients)
        {
            DateTime today = DateTime.Today;
            DateTime until = today.AddDays(DueSoonDays + 1);
            var statuses = new[] { "Đang mượn", "Trả một phần", "Chờ duyệt trả" };

            var candidates = context.BorrowTickets.AsNoTracking()
                .Where(t => t.Status != null && statuses.Contains(t.Status) && t.DueDate >= today && t.DueDate < until)
                .ToList();

            var ticketIds = candidates.Select(t => t.TicketID).ToList();
            var unreturnedCounts = context.BorrowDetails.AsNoTracking()
                .Where(d => ticketIds.Contains(d.TicketID) && !d.IsReturned)
                .GroupBy(d => d.TicketID)
                .Select(g => new { TicketID = g.Key, Count = g.Count() })
                .ToDictionary(x => x.TicketID, x => x.Count);

            var readerIds = candidates.Select(t => t.UserID).Distinct().ToList();
            var readers = context.Users.AsNoTracking()
                .Where(u => readerIds.Contains(u.UserID))
                .ToDictionary(u => u.UserID);

            var currentKeys = new HashSet<string>();
            foreach (var ticket in candidates)
            {
                if (!unreturnedCounts.TryGetValue(ticket.TicketID, out int remaining) || remaining <= 0)
                {
                    continue;
                }

                string key = $"due-soon:{ticket.TicketID}";
                currentKeys.Add(key);
                string reader = readers.TryGetValue(ticket.UserID, out var user)
                    ? DisplayReader(user)
                    : $"Độc giả #{ticket.UserID}";
                Upsert(context, recipients, new Notice(
                    CategoryBorrow,
                    TypeDueSoon,
                    key,
                    $"Phiếu {ticket.Code} sắp đến hạn",
                    $"Phiếu {ticket.Code} của {reader} đến hạn {ticket.DueDate:dd/MM/yyyy}. Còn {remaining} cuốn chưa trả.",
                    ticket.TicketID,
                    DetailUrl(ticket.TicketID),
                    false));
            }

            var openKeys = context.StaffNotifications
                .Where(n => n.NotificationType == TypeDueSoon && !n.IsClosed && !n.IsDeleted)
                .Select(n => n.EventKey)
                .Distinct()
                .ToList();

            foreach (string key in openKeys.Where(k => !currentKeys.Contains(k)))
            {
                CloseExisting(context, key, "Đã đóng nhắc sắp đến hạn", "Phiếu không còn trong nhóm sắp đến hạn hoặc đã được xử lý.");
            }
        }

        private static void SyncStockNotifications(DataContext context, RecipientCache recipients)
        {
            var books = context.Books.AsNoTracking().ToList();
            foreach (var book in books)
            {
                ApplyStockState(context, recipients, book);
            }
        }

        private static void ApplyStockState(DataContext context, RecipientCache recipients, tblBook book)
        {
            string lowKey = $"low-stock:{book.BookID}";
            string outKey = $"out-of-stock:{book.BookID}";
            string abnormalKey = $"abnormal-stock:{book.BookID}";
            string label = $"[{book.Code}] {book.Title}";

            if (book.IsActive != true)
            {
                CloseExisting(context, lowKey, "Đã đóng cảnh báo sắp hết", $"Sách {label} không còn lưu hành.");
                CloseExisting(context, outKey, "Đã đóng cảnh báo hết hàng", $"Sách {label} không còn lưu hành.");
                CloseExisting(context, abnormalKey, "Đã đóng cảnh báo tồn kho", $"Sách {label} không còn lưu hành.");
                return;
            }

            if (book.AvailableQuantity < 0 || book.AvailableQuantity > book.Quantity)
            {
                Upsert(context, recipients, new Notice(
                    CategoryBook,
                    TypeAbnormalStock,
                    abnormalKey,
                    $"Tồn kho bất thường {book.Code}",
                    $"Sách {label} có số lượng khả dụng {book.AvailableQuantity} so với tổng kho {book.Quantity}.",
                    book.BookID,
                    BookUrl(book.BookID),
                    false));
                CloseExisting(context, lowKey, "Đã đóng cảnh báo sắp hết", $"Sách {label} chuyển sang cảnh báo tồn kho bất thường.");
                CloseExisting(context, outKey, "Đã đóng cảnh báo hết hàng", $"Sách {label} chuyển sang cảnh báo tồn kho bất thường.");
                return;
            }

            CloseExisting(context, abnormalKey, "Tồn kho đã về mức hợp lệ", $"Sách {label} không còn lệch tồn kho.");

            if (book.AvailableQuantity == 0)
            {
                Upsert(context, recipients, new Notice(
                    CategoryBook,
                    TypeOutOfStock,
                    outKey,
                    $"Sách hết hàng {book.Code}",
                    $"Sách {label} đã hết bản khả dụng (0/{book.Quantity}).",
                    book.BookID,
                    BookUrl(book.BookID),
                    false));
                CloseExisting(context, lowKey, "Đã đóng cảnh báo sắp hết", $"Sách {label} đã hết hàng.");
                return;
            }

            CloseExisting(context, outKey, "Sách đã có bản khả dụng", $"Sách {label} không còn hết hàng.");

            if (book.AvailableQuantity <= LowStockMax)
            {
                Upsert(context, recipients, new Notice(
                    CategoryBook,
                    TypeLowStock,
                    lowKey,
                    $"Sách sắp hết {book.Code}",
                    $"Sách {label} còn {book.AvailableQuantity}/{book.Quantity} bản khả dụng.",
                    book.BookID,
                    BookUrl(book.BookID),
                    false));
                return;
            }

            CloseExisting(context, lowKey, "Sách đã đủ số lượng", $"Sách {label} còn {book.AvailableQuantity}/{book.Quantity} bản khả dụng.");
        }

        private static void Publish(DataContext context, Notice notice)
        {
            try
            {
                var recipients = LoadRecipients(context);
                Upsert(context, recipients, notice);
                context.SaveChanges();
            }
            catch
            {
                DetachStaffChanges(context);
            }
        }

        private static void Upsert(DataContext context, RecipientCache recipients, Notice notice)
        {
            var users = notice.Category == CategorySystem ? recipients.Admins : recipients.Staff;
            if (users.Count == 0)
            {
                return;
            }

            string title = Trim(notice.Title, 200);
            string message = Trim(notice.Message, 1500);
            string eventKey = Trim(notice.EventKey, 120);
            string? actionUrl = string.IsNullOrWhiteSpace(notice.ActionUrl) ? null : Trim(notice.ActionUrl, 300);
            var userIds = users.Select(u => u.UserID).ToList();

            var existingRows = context.StaffNotifications
                .Where(n => n.EventKey == eventKey && userIds.Contains(n.UserID))
                .ToList();
            var byUser = existingRows.ToDictionary(n => n.UserID);

            DateTime now = DateTime.Now;
            foreach (var user in users)
            {
                if (!byUser.TryGetValue(user.UserID, out var existing))
                {
                    context.StaffNotifications.Add(new tblStaffNotification
                    {
                        UserID = user.UserID,
                        Title = title,
                        Message = message,
                        Category = notice.Category,
                        NotificationType = notice.NotificationType,
                        EventKey = eventKey,
                        RelatedID = notice.RelatedId,
                        ActionUrl = actionUrl,
                        IsRead = false,
                        IsClosed = notice.IsClosed,
                        IsDeleted = false,
                        CreatedAt = now,
                        UpdatedAt = now
                    });
                    continue;
                }

                if (existing.IsDeleted)
                {
                    continue;
                }

                bool contentChanged = existing.Title != title || existing.Message != message || existing.IsClosed != notice.IsClosed;
                if (!contentChanged && existing.ActionUrl == actionUrl && existing.RelatedID == notice.RelatedId)
                {
                    continue;
                }

                existing.Title = title;
                existing.Message = message;
                existing.Category = notice.Category;
                existing.NotificationType = notice.NotificationType;
                existing.RelatedID = notice.RelatedId;
                existing.ActionUrl = actionUrl;
                existing.IsClosed = notice.IsClosed;
                existing.UpdatedAt = now;
                if (contentChanged)
                {
                    existing.IsRead = false;
                    existing.ReadAt = null;
                }
            }
        }

        private static void CloseExisting(DataContext context, string eventKey, string title, string message)
        {
            var rows = context.StaffNotifications.Local
                .Where(n => n.EventKey == eventKey && !n.IsDeleted)
                .ToList();

            var persisted = context.StaffNotifications
                .Where(n => n.EventKey == eventKey && !n.IsDeleted)
                .ToList();

            foreach (var row in persisted)
            {
                if (!rows.Any(r => r.NotificationID == row.NotificationID))
                {
                    rows.Add(row);
                }
            }

            if (rows.Count == 0)
            {
                return;
            }

            string closedTitle = Trim(title, 200);
            string closedMessage = Trim(message, 1500);
            DateTime now = DateTime.Now;
            foreach (var row in rows)
            {
                if (row.IsClosed && row.Title == closedTitle && row.Message == closedMessage)
                {
                    continue;
                }

                bool contentChanged = row.Title != closedTitle || row.Message != closedMessage || !row.IsClosed;
                row.Title = closedTitle;
                row.Message = closedMessage;
                row.IsClosed = true;
                row.UpdatedAt = now;
                if (contentChanged)
                {
                    row.IsRead = false;
                    row.ReadAt = null;
                }
            }
        }

        private static RecipientCache LoadRecipients(DataContext context)
        {
            var users = context.Users.AsNoTracking()
                .Where(u => u.IsActive == true && u.Role != null)
                .ToList();

            var staff = users.Where(u => IsRole(u, "Admin", "Librarian")).ToList();
            var admins = users.Where(u => IsRole(u, "Admin")).ToList();
            return new RecipientCache(staff, admins);
        }

        private static bool IsRole(tblUser user, params string[] roles)
        {
            return roles.Any(role => string.Equals(user.Role, role, StringComparison.OrdinalIgnoreCase));
        }

        private static string ReaderName(DataContext context, int userId)
        {
            var user = context.Users.AsNoTracking().FirstOrDefault(u => u.UserID == userId);
            return user == null ? $"Độc giả #{userId}" : DisplayReader(user);
        }

        private static string DisplayReader(tblUser user)
        {
            return string.IsNullOrWhiteSpace(user.FullName) ? (user.UserName ?? $"Độc giả #{user.UserID}") : user.FullName;
        }

        private static string DetailUrl(int ticketId) => $"/Admin/Borrow/Detail/{ticketId}";

        private static string BookUrl(long bookId) => $"/Admin/Book/Edit/{bookId}";

        private static string Trim(string value, int max)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= max)
            {
                return value ?? string.Empty;
            }

            return value.Substring(0, max - 3) + "...";
        }

        private static void DetachStaffChanges(DataContext context)
        {
            foreach (var entry in context.ChangeTracker.Entries<tblStaffNotification>().ToList())
            {
                if (entry.State == EntityState.Added)
                {
                    entry.State = EntityState.Detached;
                }
                else if (entry.State == EntityState.Modified)
                {
                    entry.State = EntityState.Unchanged;
                }
            }
        }

        private sealed record RecipientCache(List<tblUser> Staff, List<tblUser> Admins);

        private sealed record Notice(
            string Category,
            string NotificationType,
            string EventKey,
            string Title,
            string Message,
            long? RelatedId,
            string? ActionUrl,
            bool IsClosed);
    }
}
