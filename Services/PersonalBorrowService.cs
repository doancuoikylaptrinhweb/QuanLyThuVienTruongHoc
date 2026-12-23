using LibraryManagement.Models;
using Microsoft.EntityFrameworkCore;

namespace LibraryManagement.Services
{
    public sealed class BorrowedBookItem
    {
        public int TicketId { get; init; }
        public string TicketCode { get; init; } = string.Empty;
        public long BookId { get; init; }
        public string BookCode { get; init; } = string.Empty;
        public string BookTitle { get; init; } = string.Empty;
        public DateTime BorrowDate { get; init; }
        public DateTime DueDate { get; init; }
        public DateTime? ReturnDate { get; init; }
        public string TicketStatus { get; init; } = string.Empty;
        public bool IsPending { get; init; }
        public bool IsOverdue { get; init; }
        public int OverdueDays { get; init; }
        public int DaysRemaining { get; init; }
    }

    public sealed class PersonalBorrowSummary
    {
        public int UserId { get; init; }
        public string FullName { get; init; } = string.Empty;
        public string UserCode { get; init; } = string.Empty;
        public bool IsAccountActive { get; init; }
        public int MaxBorrowLimit { get; init; } = PersonalBorrowService.MaxBorrowLimit;

        /// <summary>Số cuốn sách đang giữ vật lý (chưa trả, thuộc phiếu đã duyệt).</summary>
        public int CurrentlyBorrowedBookCount => ActiveBooks.Count;

        /// <summary>Số cuốn sách đang chờ thủ thư duyệt (Pending).</summary>
        public int PendingBookCount => PendingBooks.Count;

        /// <summary>Tổng số cuốn tính vào hạn mức mượn (Đang giữ + Chờ duyệt).</summary>
        public int TotalHeldBookCount => ActiveBooks.Count + PendingBooks.Count;

        public int RemainingQuota => Math.Max(0, MaxBorrowLimit - TotalHeldBookCount);
        public bool HasReachedLimit => TotalHeldBookCount >= MaxBorrowLimit;
        public bool HasOverdueBooks => OverdueBooks.Count > 0;

        public List<BorrowedBookItem> ActiveBooks { get; init; } = new();
        public List<BorrowedBookItem> PendingBooks { get; init; } = new();
        public List<BorrowedBookItem> OverdueBooks => ActiveBooks.Where(b => b.IsOverdue).ToList();
        public List<tblBorrowTicket> RecentTickets { get; init; } = new();
        public Dictionary<int, List<string>> TicketBookTitles { get; init; } = new();
    }

    /// <summary>
    /// Dịch vụ tra cứu phiếu mượn – trả sách cá nhân theo đúng UserID đã xác thực từ ClaimsPrincipal.
    /// Tính chính xác theo từng cuốn trong tblBorrowDetail (không nhầm lẫn với số phiếu).
    /// </summary>
    public class PersonalBorrowService
    {
        public const int MaxBorrowLimit = BookInventoryService.MaxBorrowLimitPerUser; // 3 cuốn

        private static readonly string[] ActiveHoldingStatuses =
        {
            "Đang mượn",
            "Trả một phần",
            "Chờ duyệt trả",
            "Quá hạn"
        };

        private readonly DataContext _db;

        public PersonalBorrowService(DataContext db)
        {
            _db = db;
        }

        public async Task<PersonalBorrowSummary?> GetSummaryAsync(int userId, CancellationToken ct = default)
        {
            if (userId <= 0)
            {
                return null;
            }

            var user = await _db.Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.UserID == userId, ct);

            if (user == null)
            {
                return null;
            }

            var tickets = await _db.BorrowTickets.AsNoTracking()
                .Where(t => t.UserID == userId)
                .OrderByDescending(t => t.TicketID)
                .ToListAsync(ct);

            var ticketIds = tickets.Select(t => t.TicketID).ToList();
            var details = ticketIds.Count == 0
                ? new List<tblBorrowDetail>()
                : await _db.BorrowDetails.AsNoTracking()
                    .Where(d => ticketIds.Contains(d.TicketID))
                    .OrderBy(d => d.DetailID)
                    .ToListAsync(ct);

            var bookIds = details.Select(d => d.BookID).Distinct().ToList();
            var books = bookIds.Count == 0
                ? new Dictionary<long, tblBook>()
                : await _db.Books.AsNoTracking()
                    .Where(b => bookIds.Contains(b.BookID))
                    .ToDictionaryAsync(b => b.BookID, ct);

            DateTime today = DateTime.Today;
            var activeBooks = new List<BorrowedBookItem>();
            var pendingBooks = new List<BorrowedBookItem>();
            var ticketBookTitles = new Dictionary<int, List<string>>();

            foreach (var ticket in tickets)
            {
                var ticketDetails = details.Where(d => d.TicketID == ticket.TicketID).ToList();
                var titleList = new List<string>();

                foreach (var detail in ticketDetails)
                {
                    books.TryGetValue(detail.BookID, out var book);
                    string bookCode = book?.Code ?? $"MS{detail.BookID:D4}";
                    string bookTitle = book?.Title ?? $"Sách #{detail.BookID}";
                    titleList.Add($"[{bookCode}] {bookTitle}");

                    if (detail.IsReturned)
                    {
                        continue;
                    }

                    string status = ticket.Status ?? string.Empty;
                    bool isPending = string.Equals(status, "Pending", StringComparison.OrdinalIgnoreCase);
                    bool isActiveHolding = ActiveHoldingStatuses.Contains(status);

                    if (!isPending && !isActiveHolding)
                    {
                        continue;
                    }

                    DateTime effectiveDueDate = detail.DueDate ?? ticket.DueDate;
                    int diffDays = (effectiveDueDate.Date - today).Days;
                    bool isOverdue = !isPending && diffDays < 0;

                    var item = new BorrowedBookItem
                    {
                        TicketId = ticket.TicketID,
                        TicketCode = ticket.Code,
                        BookId = detail.BookID,
                        BookCode = bookCode,
                        BookTitle = bookTitle,
                        BorrowDate = ticket.BorrowDate,
                        DueDate = effectiveDueDate,
                        ReturnDate = detail.ReturnDate ?? ticket.ReturnDate,
                        TicketStatus = isPending ? "Chờ thủ thư duyệt" : status,
                        IsPending = isPending,
                        IsOverdue = isOverdue,
                        OverdueDays = isOverdue ? Math.Abs(diffDays) : 0,
                        DaysRemaining = diffDays
                    };

                    if (isPending)
                    {
                        pendingBooks.Add(item);
                    }
                    else
                    {
                        activeBooks.Add(item);
                    }
                }

                ticketBookTitles[ticket.TicketID] = titleList;
            }

            return new PersonalBorrowSummary
            {
                UserId = user.UserID,
                FullName = user.FullName ?? user.UserName ?? $"Độc giả #{user.UserID}",
                UserCode = user.Code,
                IsAccountActive = user.IsActive == true,
                ActiveBooks = activeBooks.OrderBy(b => b.DueDate).ToList(),
                PendingBooks = pendingBooks.OrderByDescending(b => b.TicketId).ToList(),
                RecentTickets = tickets.Take(10).ToList(),
                TicketBookTitles = ticketBookTitles
            };
        }
    }
}
