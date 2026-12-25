using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using LibraryManagement.Models;
using LibraryManagement.Services;

namespace LibraryManagement.Areas.Admin.Controllers
{
    [Area("Admin")]
    [Authorize(Roles = "Admin,Librarian")] // Phân quyền cấp CONTROLLER: Admin và Thủ thư
    public class BorrowController : AdminBaseController
    {
        private readonly DataContext _context;
        private readonly BorrowExtensionService _extensionService;
        private readonly FineService _fineService;

        private static readonly string[] ReturnableStatuses =
        {
            "Đang mượn",
            "Trả một phần",
            "Quá hạn",
            "Chờ duyệt trả"
        };

        private static bool CanReturnTicket(tblBorrowTicket? ticket) =>
            ticket != null && ticket.Status != null && ReturnableStatuses.Contains(ticket.Status);

        public BorrowController(DataContext context, BorrowExtensionService extensionService, FineService fineService)
        {
            _context = context;
            _extensionService = extensionService;
            _fineService = fineService;
        }

        private (int UserId, string DisplayName) GetCurrentAdminInfo()
        {
            var idClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                       ?? User.FindFirst("UserID")?.Value;
            int uid = int.TryParse(idClaim, out int parsed) ? parsed : 0;
            string name = User.FindFirst(ClaimTypes.GivenName)?.Value
                       ?? User.Identity?.Name
                       ?? "Quản trị viên";
            return (uid, name);
        }

        // 1. DANH SÁCH PHIẾU MƯỢN & TÌM KIẾM
        [HttpGet]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult Index(string? keyword)
        {
            var query = _context.BorrowTickets.AsQueryable();

            if (!string.IsNullOrWhiteSpace(keyword))
            {
                string term = keyword.Trim().ToLower();
                // Tìm User ID phù hợp
                var matchedUserIds = _context.Users
                    .Where(u => (u.FullName != null && u.FullName.ToLower().Contains(term)) ||
                                (u.UserName != null && u.UserName.ToLower().Contains(term)) ||
                                (u.UserCode != null && u.UserCode.ToLower().Contains(term)))
                    .Select(u => u.UserID).ToList();

                // Tìm Book ID phù hợp
                var matchedBookIds = _context.Books
                    .Where(b => (b.Title != null && b.Title.ToLower().Contains(term)) ||
                                (b.BookCode != null && b.BookCode.ToLower().Contains(term)))
                    .Select(b => b.BookID).ToList();

                var matchedTicketIdsFromBooks = _context.BorrowDetails
                    .Where(d => matchedBookIds.Contains(d.BookID))
                    .Select(d => d.TicketID).ToList();

                query = query.Where(t =>
                    (t.TicketCode != null && t.TicketCode.ToLower().Contains(term)) ||
                    (t.ReturnCode != null && t.ReturnCode.ToLower().Contains(term)) ||
                    (t.Status != null && t.Status.ToLower().Contains(term)) ||
                    matchedUserIds.Contains(t.UserID) ||
                    matchedTicketIdsFromBooks.Contains(t.TicketID)
                );

                ViewBag.Keyword = keyword;
            }

            var listTickets = query.OrderByDescending(t => t.TicketID).ToList();
            var ticketIds = listTickets.Select(t => t.TicketID).ToList();

            // Lấy thông tin độc giả
            ViewBag.Users = _context.Users.ToDictionary(u => u.UserID, u => u);

            // Lấy toàn bộ danh sách chi tiết sách của các phiếu mượn
            var allDetails = _context.BorrowDetails.Where(d => ticketIds.Contains(d.TicketID)).ToList();
            ViewBag.TicketDetails = allDetails.GroupBy(d => d.TicketID).ToDictionary(g => g.Key, g => g.ToList());

            // Lấy thông tin sách
            var bookIds = allDetails.Select(d => d.BookID).Distinct().ToList();
            ViewBag.Books = _context.Books.Where(b => bookIds.Contains(b.BookID)).ToDictionary(b => b.BookID, b => b);

            // Thống kê số lần gia hạn Online & Admin theo từng phiếu
            var extList = ticketIds.Count == 0
                ? new List<tblBorrowExtension>()
                : _context.BorrowExtensions.Where(e => ticketIds.Contains(e.TicketID)).ToList();

            var onlineCounts = new Dictionary<int, int>();
            var adminCounts = new Dictionary<int, int>();
            foreach (var t in listTickets)
            {
                int oCnt = extList.Count(e => e.TicketID == t.TicketID && e.ExtensionType == "Online");
                if (oCnt == 0 && (t.Note ?? string.Empty).Contains("[Gia hạn", StringComparison.OrdinalIgnoreCase))
                    oCnt = 1;
                onlineCounts[t.TicketID] = oCnt;
                adminCounts[t.TicketID] = extList.Count(e => e.TicketID == t.TicketID && e.ExtensionType == "Admin");
            }
            ViewBag.OnlineExtensionCounts = onlineCounts;
            ViewBag.AdminExtensionCounts = adminCounts;
            ViewBag.OverdueFinePerDay = _fineService.OverdueFinePerDay;

            return View(listTickets);
        }

        // 2. XEM CHI TIẾT PHIẾU MƯỢN & DANH SÁCH SÁCH CHI TIẾT
        [HttpGet]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult Detail(int id)
        {
            var ticket = _context.BorrowTickets.Find(id);
            if (ticket == null)
            {
                TempData["Error"] = "Không tìm thấy phiếu mượn yêu cầu!";
                return RedirectToAction(nameof(Index));
            }

            var user = _context.Users.Find(ticket.UserID);
            ViewBag.User = user;

            var details = _context.BorrowDetails.Where(d => d.TicketID == id).ToList();
            var bookIds = details.Select(d => d.BookID).Distinct().ToList();
            var books = _context.Books.Where(b => bookIds.Contains(b.BookID)).ToDictionary(b => b.BookID, b => b);

            ViewBag.Details = details;
            ViewBag.Books = books;

            var extHistory = _context.BorrowExtensions
                .Where(e => e.TicketID == id)
                .OrderByDescending(e => e.CreatedDate)
                .ToList();
            int onlineCount = _extensionService.GetOnlineExtensionCountAsync(ticket).GetAwaiter().GetResult();
            int adminCount = extHistory.Count(e => e.ExtensionType == "Admin");

            ViewBag.ExtensionHistory = extHistory;
            ViewBag.OnlineExtensionCount = onlineCount;
            ViewBag.AdminExtensionCount = adminCount;
            ViewBag.OverdueFinePerDay = _fineService.OverdueFinePerDay;
            ViewBag.TotalOverdueFine = details.Sum(d => d.FineAmount);
            ViewBag.TotalCompensation = details.Sum(d => d.CompensationAmount);
            ViewBag.TotalUnpaidFine = details.Where(d => d.EffectivePaymentStatus == "Unpaid").Sum(d => d.TotalCharge);
            ViewBag.TotalPaidFine = details.Where(d => d.EffectivePaymentStatus == "Paid").Sum(d => d.TotalCharge);

            return View(ticket);
        }

        // 2B. ADMIN GIA HẠN THỦ CÔNG TOÀN BỘ PHIẾU MƯỢN
        [HttpPost]
        [Authorize(Roles = "Admin,Librarian")]
        public async Task<IActionResult> ExtendTicket(int ticketId, int days = 7, string? reason = null)
        {
            var (adminId, adminName) = GetCurrentAdminInfo();
            var result = await _extensionService.AdminExtendTicketAsync(ticketId, days, reason, adminId, adminName);

            if (result.Success)
                TempData["Success"] = result.Message;
            else
                TempData["Error"] = result.Message;

            return RedirectToAction(nameof(Detail), new { id = ticketId });
        }

        // 2C. ADMIN GIA HẠN THỦ CÔNG TỪNG CUỐN SÁCH TRONG PHIẾU
        [HttpPost]
        [Authorize(Roles = "Admin,Librarian")]
        public async Task<IActionResult> ExtendBookItem(int detailId, int ticketId, int days = 7, string? reason = null)
        {
            var (adminId, adminName) = GetCurrentAdminInfo();
            var result = await _extensionService.AdminExtendBookItemAsync(detailId, days, reason, adminId, adminName);

            if (result.Success)
                TempData["Success"] = result.Message;
            else
                TempData["Error"] = result.Message;

            return RedirectToAction(nameof(Detail), new { id = ticketId });
        }

        // API TÌM KIẾM ĐỘC GIẢ THEO MÃ HOẶC TÊN (DÙNG CHO Ô TÌM KIẾM KHI LẬP PHIẾU MƯỢN)
        [HttpGet]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult SearchReaders(string? keyword)
        {
            if (string.IsNullOrWhiteSpace(keyword))
            {
                return Json(new { success = true, data = Array.Empty<object>() });
            }

            string term = keyword.Trim().ToLowerInvariant();

            var matched = _context.Users
                .Where(u => u.IsActive == true)
                .ToList()
                .Where(u =>
                    u.Code.ToLowerInvariant().Contains(term) ||
                    (u.UserCode != null && u.UserCode.ToLowerInvariant().Contains(term)) ||
                    (u.FullName != null && u.FullName.ToLowerInvariant().Contains(term)) ||
                    (u.UserName != null && u.UserName.ToLowerInvariant().Contains(term)) ||
                    (u.Email != null && u.Email.ToLowerInvariant().Contains(term))
                )
                .OrderByDescending(u => u.Code.Equals(term, StringComparison.OrdinalIgnoreCase))
                .ThenBy(u => u.Role == "Reader" ? 0 : 1)
                .ThenBy(u => u.UserID)
                .Take(10)
                .Select(u => new
                {
                    userId = u.UserID,
                    code = u.Code,
                    fullName = u.FullName ?? u.UserName ?? "Bạn đọc",
                    userName = u.UserName ?? "",
                    email = u.Email ?? "",
                    roleLabel = u.Role == "Admin" ? "Quản trị" : (u.Role == "Librarian" ? "Thủ thư" : "Độc giả")
                })
                .ToList();

            return Json(new { success = true, data = matched });
        }

        // API TÌM KIẾM SÁCH THEO MÃ SÁCH, TÊN SÁCH HOẶC ISBN (DÙNG CHO Ô TÌM KIẾM KHI LẬP PHIẾU MƯỢN)
        [HttpGet]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult SearchBooks(string? keyword)
        {
            if (string.IsNullOrWhiteSpace(keyword))
            {
                return Json(new { success = true, data = Array.Empty<object>() });
            }

            string term = keyword.Trim().ToLowerInvariant();

            var matched = _context.Books
                .Where(b => b.IsActive == true)
                .ToList()
                .Where(b =>
                    b.Code.ToLowerInvariant().Contains(term) ||
                    (b.BookCode != null && b.BookCode.ToLowerInvariant().Contains(term)) ||
                    (b.Title != null && b.Title.ToLowerInvariant().Contains(term)) ||
                    (b.Summary != null && b.Summary.ToLowerInvariant().Contains(term)) ||
                    (b.Contents != null && b.Contents.ToLowerInvariant().Contains(term))
                )
                .OrderByDescending(b => b.Code.Equals(term, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(b => b.AvailableQuantity > 0)
                .ThenBy(b => b.BookID)
                .Take(10)
                .Select(b => new
                {
                    bookId = b.BookID,
                    code = b.Code,
                    title = b.Title ?? "Sách thư viện",
                    availableQuantity = b.AvailableQuantity,
                    totalQuantity = b.Quantity
                })
                .ToList();

            return Json(new { success = true, data = matched });
        }

        // 3. LẬP PHIẾU MƯỢN MỚI (GET) - CHO PHÉP CHỌN NHIỀU ĐẦU SÁCH
        [HttpGet]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult Create()
        {
            // Danh sách độc giả
            var users = _context.Users.Where(u => u.IsActive == true).ToList()
                .Select(u => new {
                    UserID = u.UserID,
                    DisplayText = $"[{u.Code}] {u.FullName ?? u.UserName} ({(u.Role == "Admin" ? "Quản trị" : (u.Role == "Librarian" ? "Thủ thư" : "Độc giả"))})"
                }).ToList();
            ViewBag.UserList = new SelectList(users, "UserID", "DisplayText");

            // Danh sách sách CÒN KHẢ DỤNG TRÊN KỆ
            var availableBooks = _context.Books
                .Where(b => b.IsActive == true && b.AvailableQuantity > 0)
                .OrderBy(b => b.BookID)
                .ToList();
            ViewBag.AvailableBooks = availableBooks;

            // Mã phiếu mượn dự kiến
            int nextId = (_context.BorrowTickets.Max(t => (int?)t.TicketID) ?? 0) + 1;
            ViewBag.PreviewTicketCode = $"PM{nextId:D4}";

            return View();
        }

        // 3. LẬP PHIẾU MƯỢN MỚI (POST) - CẬP NHẬT TỒN KHO NGUYÊN TỬ + TRANSACTION
        [HttpPost]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult Create(tblBorrowTicket ticket, List<long>? selectedBookIds, long? bookId)
        {
            // Hỗ trợ cả danh sách nhiều sách hoặc 1 cuốn đơn lẻ
            var bookIds = new List<long>();
            if (selectedBookIds != null && selectedBookIds.Count > 0)
            {
                bookIds.AddRange(selectedBookIds);
            }
            else if (bookId.HasValue && bookId.Value > 0)
            {
                bookIds.Add(bookId.Value);
            }

            // Loại bỏ các ID trùng lặp nếu có
            bookIds = bookIds.Distinct().ToList();

            if (ticket.UserID <= 0)
            {
                ModelState.AddModelError("UserID", "Vui lòng chọn độc giả mượn sách!");
            }
            else
            {
                var borrower = _context.Users.Find(ticket.UserID);
                if (borrower == null || borrower.IsActive != true)
                {
                    ModelState.AddModelError("UserID", "Tài khoản độc giả không tồn tại hoặc hiện đang bị khóa!");
                }
            }

            if (bookIds.Count == 0)
            {
                ModelState.AddModelError("", "Vui lòng chọn ít nhất một cuốn sách để lập phiếu mượn!");
            }
            else
            {
                foreach (var bId in bookIds)
                {
                    var bk = _context.Books.Find(bId);
                    if (bk == null || bk.IsActive != true)
                    {
                        ModelState.AddModelError("", $"Cuốn sách ID #{bId} không tồn tại hoặc đã ngừng lưu hành (xóa mềm)!");
                    }
                }
            }

            if (ModelState.IsValid)
            {
                // SỬ DỤNG DATABASE TRANSACTION BẢO ĐẢM TÍNH TOÀN VẸN ACID
                using var transaction = _context.Database.BeginTransaction();
                try
                {
                    ticket.BorrowDate = DateTime.Now;
                    ticket.Status = "Đang mượn";

                    if (string.IsNullOrWhiteSpace(ticket.TicketCode))
                    {
                        int nextId = (_context.BorrowTickets.Max(t => (int?)t.TicketID) ?? 0) + 1;
                        ticket.TicketCode = $"PM{nextId:D4}";
                    }

                    _context.BorrowTickets.Add(ticket);
                    _context.SaveChanges();

                    // CẬP NHẬT TỒN KHO NGUYÊN TỬ VÀ THÊM CHI TIẾT SÁCH
                    foreach (var bId in bookIds)
                    {
                        var bookInfo = _context.Books.Find(bId);
                        string bookTitle = bookInfo != null ? $"[{bookInfo.Code}] {bookInfo.Title}" : $"Sách #{bId}";

                        // CÂU LỆNH NGUYÊN TỬ: Kiểm tra và trừ kho trong 1 thao tác SQL duy nhất
                        // WHERE [BookID] = @bId AND [AvailableQuantity] > 0
                        int rowsAffected = _context.Database.ExecuteSqlInterpolated(
                            $"UPDATE [dbo].[tblBook] SET [AvailableQuantity] = [AvailableQuantity] - 1 WHERE [BookID] = {bId} AND [AvailableQuantity] > 0"
                        );

                        if (rowsAffected == 0)
                        {
                            // Nếu rowsAffected = 0 tức là sách đã hết ngay lúc thao tác -> Rollback!
                            throw new InvalidOperationException($"Cuốn sách '{bookTitle}' hiện không còn bản khả dụng trên kệ!");
                        }

                        // Lưu chi tiết sách mượn
                        var detail = new tblBorrowDetail
                        {
                            TicketID = ticket.TicketID,
                            BookID = bId,
                            FineAmount = 0,
                            IsReturned = false,
                            ReturnDate = null,
                            Note = null
                        };
                        _context.BorrowDetails.Add(detail);
                    }

                    _context.SaveChanges();
                    transaction.Commit();

                    TempData["Success"] = $"Lập thành công phiếu mượn [{ticket.Code}] gồm {bookIds.Count} cuốn sách với giao dịch nguyên tử an toàn!";
                    return RedirectToAction(nameof(Detail), new { id = ticket.TicketID });
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    TempData["Error"] = $"Không thể lập phiếu mượn: {ex.Message}";
                }
            }

            // Nạp lại dữ liệu nếu lỗi
            var users = _context.Users.Where(u => u.IsActive == true).ToList()
                .Select(u => new {
                    UserID = u.UserID,
                    DisplayText = $"[{u.Code}] {u.FullName ?? u.UserName}"
                }).ToList();
            ViewBag.UserList = new SelectList(users, "UserID", "DisplayText");
            ViewBag.AvailableBooks = _context.Books.Where(b => b.IsActive == true && b.AvailableQuantity > 0).OrderBy(b => b.BookID).ToList();

            return View(ticket);
        }

        // 4. HOÀN KHO TỪNG BẢN SÁCH RIÊNG LẺ - BẢO ĐẢM HOÀN KHO ĐÚNG 1 LẦN
        [HttpPost]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult ReturnBookItem(int detailId, string? returnNote)
        {
            var detail = _context.BorrowDetails.Find(detailId);
            if (detail == null)
            {
                TempData["Error"] = "Không tìm thấy chi tiết sách cần hoàn kho!";
                return RedirectToAction(nameof(Index));
            }

            int ticketId = detail.TicketID;
            long bookId = detail.BookID;

            var ticketCheck = _context.BorrowTickets.AsNoTracking().FirstOrDefault(t => t.TicketID == ticketId);
            if (!CanReturnTicket(ticketCheck))
            {
                TempData["Error"] = $"Không thể hoàn kho sách vì phiếu [{ticketCheck?.Code ?? $"PM{ticketId:D4}"}] đang ở trạng thái '{ticketCheck?.Status ?? "không hợp lệ"}'.";
                return RedirectToAction(nameof(Detail), new { id = ticketId });
            }

            var (adminId, adminName) = GetCurrentAdminInfo();

            using var transaction = _context.Database.BeginTransaction();
            try
            {
                DateTime now = DateTime.Now;
                DateTime effectiveDue = _fineService.GetEffectiveDueDate(detail, ticketCheck!);
                int overdueDays = _fineService.CalculateOverdueDays(effectiveDue, now);
                decimal overdueFine = _fineService.CalculateOverdueFine(effectiveDue, now);
                string? paymentStatus = overdueFine > 0 ? "Unpaid" : null;
                string returnStatus = "Returned";

                // THAO TÁC NGUYÊN TỬ CÓ ĐIỀU KIỆN [IsReturned] = 0
                // Chỉ cập nhật nếu cuốn sách này CHƯA TỪNG được hoàn kho / báo mất / báo hỏng
                int updated = _context.Database.ExecuteSqlInterpolated(
                    $@"UPDATE [dbo].[tblBorrowDetail]
                       SET [IsReturned] = 1,
                           [ReturnStatus] = {returnStatus},
                           [ReturnDate] = {now},
                           [FineAmount] = {overdueFine},
                           [FinePaymentStatus] = {paymentStatus},
                           [Note] = {returnNote},
                           [ProcessedByUserID] = {adminId},
                           [ProcessedByName] = {adminName}
                       WHERE [DetailID] = {detailId} AND [IsReturned] = 0"
                );

                if (updated == 0)
                {
                    // Đã được xử lý trước đó -> Rollback, không hoàn kho/tính phạt lần 2 (Idempotency)
                    transaction.Rollback();
                    TempData["Error"] = "Bản sách này đã được xử lý trước đó! Không thể hoàn kho lặp lại.";
                    return RedirectToAction(nameof(Detail), new { id = ticketId });
                }

                // CẬP NHẬT TĂNG TỒN KHO NGUYÊN TỬ (Chỉ chạy khi updated == 1)
                _context.Database.ExecuteSqlInterpolated(
                    $"UPDATE [dbo].[tblBook] SET [AvailableQuantity] = [AvailableQuantity] + 1 WHERE [BookID] = {bookId}"
                );

                // Đọc lại chi tiết mới nhất từ DB để xác định trạng thái tổng hợp của phiếu
                var allDetails = _context.BorrowDetails.AsNoTracking().Where(d => d.TicketID == ticketId).ToList();

                var ticket = _context.BorrowTickets.Find(ticketId);
                if (ticket != null)
                {
                    bool allProcessed = allDetails.All(d => d.IsReturned);
                    ticket.Status = _fineService.ResolveTicketStatus(allDetails, ticket.Status);
                    if (allProcessed)
                    {
                        ticket.ReturnDate = now;
                        if (string.IsNullOrWhiteSpace(ticket.ReturnCode))
                        {
                            ticket.ReturnCode = $"PT{ticket.TicketID:D4}";
                        }
                    }
                    _context.BorrowTickets.Update(ticket);
                    _context.SaveChanges();
                }

                transaction.Commit();
                var book = _context.Books.Find(bookId);
                string fineMsg = overdueFine > 0
                    ? $" Phát sinh phạt quá hạn {overdueDays} ngày: {overdueFine:N0} VNĐ (Chưa nộp)."
                    : " Trả đúng hạn, không phát sinh tiền phạt.";
                TempData["Success"] = $"Đã hoàn kho thành công cuốn sách [{book?.Code ?? "MS"}] và tăng lại 1 tồn kho!{fineMsg}";
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                TempData["Error"] = $"Lỗi khi hoàn kho sách: {ex.Message}";
            }

            return RedirectToAction(nameof(Detail), new { id = ticketId });
        }

        // 5. HOÀN KHO TOÀN BỘ CÁC BẢN SÁCH CÒN LẠI TRONG PHIẾU MƯỢN
        [HttpPost]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult ReturnTicket(int id, string? returnNote)
        {
            var ticket = _context.BorrowTickets.Find(id);
            if (ticket == null)
            {
                TempData["Error"] = "Không tìm thấy phiếu mượn yêu cầu!";
                return RedirectToAction(nameof(Index));
            }

            if (!CanReturnTicket(ticket))
            {
                TempData["Error"] = $"Không thể hoàn kho phiếu [{ticket.Code}] vì phiếu đang ở trạng thái '{ticket.Status}'.";
                return RedirectToAction(nameof(Detail), new { id });
            }

            var (adminId, adminName) = GetCurrentAdminInfo();

            using var transaction = _context.Database.BeginTransaction();
            try
            {
                DateTime now = DateTime.Now;
                var unreturnedDetails = _context.BorrowDetails.AsNoTracking().Where(d => d.TicketID == id && !d.IsReturned).ToList();

                if (unreturnedDetails.Count == 0)
                {
                    TempData["Error"] = "Tất cả các bản sách trong phiếu này đã được xử lý trước đó!";
                    return RedirectToAction(nameof(Detail), new { id });
                }

                int countReturned = 0;
                decimal totalFineAdded = 0;
                string returnStatus = "Returned";
                foreach (var d in unreturnedDetails)
                {
                    DateTime effectiveDue = _fineService.GetEffectiveDueDate(d, ticket);
                    decimal overdueFine = _fineService.CalculateOverdueFine(effectiveDue, now);
                    string? paymentStatus = overdueFine > 0 ? "Unpaid" : null;

                    // CẬP NHẬT NGUYÊN TỬ CÓ ĐIỀU KIỆN: Chỉ cập nhật khi IsReturned = 0
                    int updated = _context.Database.ExecuteSqlInterpolated(
                        $@"UPDATE [dbo].[tblBorrowDetail]
                           SET [IsReturned] = 1,
                               [ReturnStatus] = {returnStatus},
                               [ReturnDate] = {now},
                               [FineAmount] = {overdueFine},
                               [FinePaymentStatus] = {paymentStatus},
                               [Note] = {returnNote},
                               [ProcessedByUserID] = {adminId},
                               [ProcessedByName] = {adminName}
                           WHERE [DetailID] = {d.DetailID} AND [IsReturned] = 0"
                    );

                    if (updated > 0)
                    {
                        // Hoàn kho đúng 1 lần cho từng cuốn
                        _context.Database.ExecuteSqlInterpolated(
                            $"UPDATE [dbo].[tblBook] SET [AvailableQuantity] = [AvailableQuantity] + 1 WHERE [BookID] = {d.BookID}"
                        );
                        countReturned++;
                        totalFineAdded += overdueFine;
                    }
                }

                // Cập nhật trạng thái tổng hợp của phiếu dựa trên toàn bộ chi tiết sách
                var allDetails = _context.BorrowDetails.AsNoTracking().Where(d => d.TicketID == id).ToList();
                ticket.Status = _fineService.ResolveTicketStatus(allDetails, ticket.Status);
                if (allDetails.All(d => d.IsReturned))
                {
                    ticket.ReturnDate = now;
                    if (string.IsNullOrWhiteSpace(ticket.ReturnCode))
                    {
                        ticket.ReturnCode = $"PT{ticket.TicketID:D4}";
                    }
                }
                _context.BorrowTickets.Update(ticket);
                _context.SaveChanges();

                transaction.Commit();
                string fineMsg = totalFineAdded > 0
                    ? $" Tổng phạt quá hạn phát sinh: {totalFineAdded:N0} VNĐ (Chưa nộp)."
                    : " Không phát sinh tiền phạt quá hạn.";
                TempData["Success"] = $"Hoàn kho thành công {countReturned} bản sách! Mã trả sách: [{ticket.ReturnCode}].{fineMsg}";
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                TempData["Error"] = $"Lỗi khi hoàn kho phiếu mượn: {ex.Message}";
            }

            return RedirectToAction(nameof(Detail), new { id });
        }

        // 6. ACTION COMPATIBILITY: Hỗ trợ nút trả nhanh từ trang Index
        [HttpPost]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult ReturnBook(int id)
        {
            var ticket = _context.BorrowTickets.AsNoTracking().FirstOrDefault(t => t.TicketID == id);
            if (ticket == null)
            {
                TempData["Error"] = "Không tìm thấy phiếu mượn yêu cầu!";
                return RedirectToAction(nameof(Index));
            }
            if (!CanReturnTicket(ticket))
            {
                TempData["Error"] = $"Không thể trả sách cho phiếu [{ticket.Code}] vì phiếu đang ở trạng thái '{ticket.Status}'.";
                return RedirectToAction(nameof(Detail), new { id });
            }
            return ReturnTicket(id, "Hoàn kho toàn bộ qua nút thao tác nhanh");
        }

        // ==================== NEW: APPROVAL WORKFLOW ====================
        // 7. LIST PENDING BORROW & RETURN REQUESTS (Admin/Librarian)
        [HttpGet]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult PendingRequests()
        {
            var pending = _context.BorrowTickets
                .Where(t => t.Status == "Pending" || t.Status == "Chờ duyệt trả")
                .OrderByDescending(t => t.TicketID)
                .ToList();

            // Load related details and books for display
            var ticketIds = pending.Select(t => t.TicketID).ToList();
            var allDetails = _context.BorrowDetails.Where(d => ticketIds.Contains(d.TicketID)).ToList();
            ViewBag.TicketDetails = allDetails.GroupBy(d => d.TicketID).ToDictionary(g => g.Key, g => g.ToList());
            var bookIds = allDetails.Select(d => d.BookID).Distinct().ToList();
            ViewBag.Books = _context.Books.Where(b => bookIds.Contains(b.BookID)).ToDictionary(b => b.BookID, b => b);
            ViewBag.Users = _context.Users.ToDictionary(u => u.UserID, u => u);
            return View(pending);
        }

        // 8. APPROVE BORROW REQUEST
        [HttpPost]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult ApproveRequest(int id)
        {
            var ticket = _context.BorrowTickets.Find(id);
            if (ticket == null || ticket.Status != "Pending")
            {
                TempData["Error"] = "Phiếu không tồn tại hoặc không ở trạng thái chờ duyệt.";
                return RedirectToAction(nameof(PendingRequests));
            }

            var details = _context.BorrowDetails.Where(d => d.TicketID == id).ToList();
            if (!details.Any())
            {
                TempData["Error"] = "Phiếu không có chi tiết sách để duyệt.";
                return RedirectToAction(nameof(PendingRequests));
            }

            using var transaction = _context.Database.BeginTransaction();
            try
            {
                // Update ticket info
                ticket.Status = "Đang mượn";
                ticket.BorrowDate = DateTime.Now;
                if (ticket.DueDate <= ticket.BorrowDate)
                {
                    ticket.DueDate = DateTime.Now.AddDays(14);
                }
                // Ensure TicketCode exists
                if (string.IsNullOrWhiteSpace(ticket.TicketCode))
                {
                    int nextId = (_context.BorrowTickets.Max(t => (int?)t.TicketID) ?? 0) + 1;
                    ticket.TicketCode = $"PM{nextId:D4}";
                }
                _context.BorrowTickets.Update(ticket);

                // Decrement stock for each book atomically
                foreach (var d in details)
                {
                    int rowsAffected = _context.Database.ExecuteSqlInterpolated(
                        $"UPDATE [dbo].[tblBook] SET [AvailableQuantity] = [AvailableQuantity] - 1 WHERE [BookID] = {d.BookID} AND [AvailableQuantity] > 0");
                    if (rowsAffected == 0)
                    {
                        throw new InvalidOperationException($"Sách ID {d.BookID} không còn tồn kho để duyệt phiếu.");
                    }
                }

                _context.SaveChanges();
                transaction.Commit();
                TempData["Success"] = $"Đã duyệt phiếu mượn [{ticket.Code}] và giảm tồn kho cho các cuốn sách.";
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                TempData["Error"] = $"Lỗi duyệt phiếu: {ex.Message}";
            }
            return RedirectToAction(nameof(PendingRequests));
        }

        // 9. REJECT BORROW REQUEST
        [HttpPost]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult RejectRequest(int id, string? rejectReason)
        {
            var ticket = _context.BorrowTickets.Find(id);
            if (ticket == null || ticket.Status != "Pending")
            {
                TempData["Error"] = "Phiếu không tồn tại hoặc không ở trạng thái chờ duyệt.";
                return RedirectToAction(nameof(PendingRequests));
            }
            ticket.Status = "Từ chối";
            ticket.Note = string.IsNullOrWhiteSpace(rejectReason) ? "Thủ thư từ chối yêu cầu mượn" : $"Từ chối: {rejectReason.Trim()}";
            _context.BorrowTickets.Update(ticket);
            _context.SaveChanges();
            TempData["Success"] = $"Đã từ chối yêu cầu mượn sách [{ticket.Code}].";
            return RedirectToAction(nameof(PendingRequests));
        }

        // 10. APPROVE RETURN REQUEST (THỦ THƯ XÁC NHẬN NHẬN TRẢ SÁCH VÀ HOÀN KHO NGUYÊN TỬ)
        [HttpPost]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult ApproveReturn(int id, string? returnNote)
        {
            var ticket = _context.BorrowTickets.Find(id);
            if (ticket == null)
            {
                TempData["Error"] = "Không tìm thấy phiếu mượn tương ứng.";
                return RedirectToAction(nameof(PendingRequests));
            }

            if (!CanReturnTicket(ticket))
            {
                TempData["Error"] = $"Không thể duyệt trả phiếu [{ticket.Code}] vì phiếu đang ở trạng thái '{ticket.Status}'.";
                return RedirectToAction(nameof(PendingRequests));
            }

            var (adminId, adminName) = GetCurrentAdminInfo();

            using var transaction = _context.Database.BeginTransaction();
            try
            {
                DateTime now = DateTime.Now;
                var unreturnedDetails = _context.BorrowDetails.AsNoTracking().Where(d => d.TicketID == id && !d.IsReturned).ToList();

                if (unreturnedDetails.Count == 0)
                {
                    TempData["Error"] = "Tất cả các bản sách trong phiếu này đã được xử lý trước đó!";
                    return RedirectToAction(nameof(PendingRequests));
                }

                int countReturned = 0;
                decimal totalFineAdded = 0;
                string returnStatus = "Returned";
                foreach (var d in unreturnedDetails)
                {
                    DateTime effectiveDue = _fineService.GetEffectiveDueDate(d, ticket);
                    decimal overdueFine = _fineService.CalculateOverdueFine(effectiveDue, now);
                    string? paymentStatus = overdueFine > 0 ? "Unpaid" : null;

                    // CẬP NHẬT NGUYÊN TỬ CÓ ĐIỀU KIỆN [IsReturned] = 0
                    int updated = _context.Database.ExecuteSqlInterpolated(
                        $@"UPDATE [dbo].[tblBorrowDetail]
                           SET [IsReturned] = 1,
                               [ReturnStatus] = {returnStatus},
                               [ReturnDate] = {now},
                               [FineAmount] = {overdueFine},
                               [FinePaymentStatus] = {paymentStatus},
                               [Note] = {returnNote},
                               [ProcessedByUserID] = {adminId},
                               [ProcessedByName] = {adminName}
                           WHERE [DetailID] = {d.DetailID} AND [IsReturned] = 0"
                    );

                    if (updated > 0)
                    {
                        // Hoàn kho đúng 1 lần cho từng cuốn
                        _context.Database.ExecuteSqlInterpolated(
                            $"UPDATE [dbo].[tblBook] SET [AvailableQuantity] = [AvailableQuantity] + 1 WHERE [BookID] = {d.BookID}"
                        );
                        countReturned++;
                        totalFineAdded += overdueFine;
                    }
                }

                // Cập nhật trạng thái tổng hợp của phiếu mượn
                var allDetails = _context.BorrowDetails.AsNoTracking().Where(d => d.TicketID == id).ToList();
                ticket.Status = _fineService.ResolveTicketStatus(allDetails, ticket.Status);
                if (allDetails.All(d => d.IsReturned))
                {
                    ticket.ReturnDate = now;
                    if (string.IsNullOrWhiteSpace(ticket.ReturnCode))
                    {
                        ticket.ReturnCode = $"PT{ticket.TicketID:D4}";
                    }
                }
                if (!string.IsNullOrWhiteSpace(returnNote))
                {
                    string cleanNote = returnNote.Trim();
                    ticket.Note = string.IsNullOrWhiteSpace(ticket.Note) ? cleanNote : $"{ticket.Note} | Đã nhận trả: {cleanNote}";
                }
                _context.BorrowTickets.Update(ticket);
                _context.SaveChanges();

                transaction.Commit();
                string fineMsg = totalFineAdded > 0
                    ? $" Tổng phạt quá hạn: {totalFineAdded:N0} VNĐ (Chưa nộp)."
                    : " Không phát sinh tiền phạt.";
                TempData["Success"] = $"Xác nhận trả sách thành công! Đã hoàn kho {countReturned} cuốn sách cho phiếu [{ticket.Code}].{fineMsg}";
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                TempData["Error"] = $"Lỗi khi xác nhận hoàn kho: {ex.Message}";
            }

            return RedirectToAction(nameof(PendingRequests));
        }

        // 11. BÁO MẤT HOẶC BÁO HỎNG TỪNG CUỐN SÁCH (GIẢM Quantity ĐI 1, KHÔNG TĂNG AvailableQuantity)
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult ReportLostOrDamaged(int detailId, string incidentType, decimal compensationAmount = 0, string? note = null)
        {
            if (incidentType != "Lost" && incidentType != "Damaged")
            {
                TempData["Error"] = "Loại sự cố không hợp lệ (chỉ chấp nhận Báo mất hoặc Báo hỏng).";
                return RedirectToAction(nameof(Index));
            }

            if (compensationAmount < 0)
            {
                TempData["Error"] = "Tiền bồi thường không được là số âm.";
                var errDetail = _context.BorrowDetails.AsNoTracking().FirstOrDefault(d => d.DetailID == detailId);
                return errDetail != null
                    ? RedirectToAction(nameof(Detail), new { id = errDetail.TicketID })
                    : RedirectToAction(nameof(Index));
            }

            var detail = _context.BorrowDetails.Find(detailId);
            if (detail == null)
            {
                TempData["Error"] = "Không tìm thấy chi tiết sách cần xử lý!";
                return RedirectToAction(nameof(Index));
            }

            int ticketId = detail.TicketID;
            long bookId = detail.BookID;
            var ticketCheck = _context.BorrowTickets.AsNoTracking().FirstOrDefault(t => t.TicketID == ticketId);
            if (!CanReturnTicket(ticketCheck))
            {
                TempData["Error"] = $"Không thể báo mất/hỏng vì phiếu [{ticketCheck?.Code ?? $"PM{ticketId:D4}"}] đang ở trạng thái '{ticketCheck?.Status ?? "không hợp lệ"}'.";
                return RedirectToAction(nameof(Detail), new { id = ticketId });
            }

            var (adminId, adminName) = GetCurrentAdminInfo();
            string incidentLabel = incidentType == "Lost" ? "Mất sách" : "Hỏng sách";
            string finalNote = string.IsNullOrWhiteSpace(note)
                ? $"[{incidentLabel}] Ghi nhận bởi {adminName}"
                : $"[{incidentLabel}] {note.Trim()}";
            string? paymentStatus = compensationAmount > 0 ? "Unpaid" : null;

            using var transaction = _context.Database.BeginTransaction();
            try
            {
                DateTime now = DateTime.Now;

                // Cập nhật nguyên tử chỉ khi sách chưa được xử lý (IsReturned = 0)
                int updated = _context.Database.ExecuteSqlInterpolated(
                    $@"UPDATE [dbo].[tblBorrowDetail]
                       SET [IsReturned] = 1,
                           [ReturnStatus] = {incidentType},
                           [ReturnDate] = {now},
                           [FineAmount] = 0,
                           [CompensationAmount] = {compensationAmount},
                           [FinePaymentStatus] = {paymentStatus},
                           [Note] = {finalNote},
                           [ProcessedByUserID] = {adminId},
                           [ProcessedByName] = {adminName}
                       WHERE [DetailID] = {detailId} AND [IsReturned] = 0"
                );

                if (updated == 0)
                {
                    transaction.Rollback();
                    TempData["Error"] = "Cuốn sách này đã được xử lý trước đó! Không thể báo mất/hỏng lặp lại.";
                    return RedirectToAction(nameof(Detail), new { id = ticketId });
                }

                // Giảm tổng số lượng sách vật lý (Quantity) đi 1; KHÔNG tăng AvailableQuantity
                int bookUpdated = _context.Database.ExecuteSqlInterpolated(
                    $"UPDATE [dbo].[tblBook] SET [Quantity] = [Quantity] - 1 WHERE [BookID] = {bookId} AND [Quantity] > 0"
                );
                if (bookUpdated == 0)
                {
                    throw new InvalidOperationException("Không thể giảm tổng số lượng sách vì số lượng hiện tại bằng 0.");
                }

                // Cập nhật trạng thái tổng hợp của phiếu
                var allDetails = _context.BorrowDetails.AsNoTracking().Where(d => d.TicketID == ticketId).ToList();
                var ticket = _context.BorrowTickets.Find(ticketId);
                if (ticket != null)
                {
                    ticket.Status = _fineService.ResolveTicketStatus(allDetails, ticket.Status);
                    if (allDetails.All(d => d.IsReturned))
                    {
                        ticket.ReturnDate = now;
                        if (string.IsNullOrWhiteSpace(ticket.ReturnCode))
                        {
                            ticket.ReturnCode = $"PT{ticket.TicketID:D4}";
                        }
                    }
                    _context.BorrowTickets.Update(ticket);
                    _context.SaveChanges();
                }

                transaction.Commit();
                var book = _context.Books.Find(bookId);
                string compMsg = compensationAmount > 0
                    ? $" Tiền bồi thường: {compensationAmount:N0} VNĐ (Chưa nộp)."
                    : "";
                TempData["Success"] = $"Đã ghi nhận [{incidentLabel}] cho sách [{book?.Code ?? "MS"}]. Đã giảm tổng số lượng kho (Quantity) đi 1.{compMsg}";
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                TempData["Error"] = $"Lỗi khi xử lý báo mất/hỏng: {ex.Message}";
            }

            return RedirectToAction(nameof(Detail), new { id = ticketId });
        }

        // 12. XÁC NHẬN ĐÃ THU TIỀN PHẠT / TIỀN BỒI THƯỜNG (THỦ CÔNG, CHỐNG THU TRÙNG)
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin,Librarian")]
        public IActionResult ConfirmFinePayment(int detailId)
        {
            var detail = _context.BorrowDetails.AsNoTracking().FirstOrDefault(d => d.DetailID == detailId);
            if (detail == null)
            {
                TempData["Error"] = "Không tìm thấy chi tiết khoản phạt!";
                return RedirectToAction(nameof(Index));
            }

            if (detail.TotalCharge <= 0)
            {
                TempData["Error"] = "Cuốn sách này không phát sinh tiền phạt hoặc bồi thường.";
                return RedirectToAction(nameof(Detail), new { id = detail.TicketID });
            }

            var (adminId, adminName) = GetCurrentAdminInfo();
            DateTime now = DateTime.Now;
            string paidStatus = "Paid";

            int updated = _context.Database.ExecuteSqlInterpolated(
                $@"UPDATE [dbo].[tblBorrowDetail]
                   SET [FinePaymentStatus] = {paidStatus},
                       [FinePaidDate] = {now},
                       [FineCollectedByUserID] = {adminId},
                       [FineCollectedByName] = {adminName}
                   WHERE [DetailID] = {detailId}
                     AND ([FineAmount] + [CompensationAmount]) > 0
                     AND ([FinePaymentStatus] IS NULL OR [FinePaymentStatus] <> 'Paid')"
            );

            if (updated == 0)
            {
                TempData["Error"] = "Khoản phạt này đã được xác nhận thu tiền trước đó!";
            }
            else
            {
                TempData["Success"] = $"Đã xác nhận thu {detail.TotalCharge:N0} VNĐ bởi {adminName} lúc {now:dd/MM/yyyy HH:mm}.";
            }

            return RedirectToAction(nameof(Detail), new { id = detail.TicketID });
        }

        // ==================== END NEW ====================
        }
}
