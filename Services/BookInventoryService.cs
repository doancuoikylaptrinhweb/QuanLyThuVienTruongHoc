using LibraryManagement.Models;
using Microsoft.EntityFrameworkCore;

namespace LibraryManagement.Services
{
    /// <summary>
    /// Kết quả kiểm tra tồn kho chuẩn hóa cho một đầu sách (Single Source of Truth).
    /// </summary>
    public sealed class BookInventorySnapshot
    {
        public long BookId { get; init; }
        public string BookCode { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public bool IsActive { get; init; }
        public int TotalQuantity { get; init; }
        public int StoredAvailableQuantity { get; init; }
        public int ActualBorrowedCount { get; init; }
        public int PendingCount { get; init; }
        public int ComputedAvailableQuantity { get; init; }

        public bool HasValidInventory => TotalQuantity >= 0 && ComputedAvailableQuantity >= 0;
        public bool IsConsistent => HasValidInventory && StoredAvailableQuantity == ComputedAvailableQuantity;
    }

    /// <summary>
    /// Dịch vụ tính toán và đồng bộ tồn kho sách thống nhất giữa Giao diện (Home/Admin) và Chatbot AI.
    /// Chỉ tính là đang mượn đối với các chi tiết phiếu có IsReturned == false và trạng thái phiếu thuộc nhóm đang giữ sách vật lý.
    /// </summary>
    public class BookInventoryService
    {
        public const int MaxBorrowLimitPerUser = 3;

        public static readonly string[] ActiveBorrowStatuses =
        {
            "Đang mượn",
            "Trả một phần",
            "Quá hạn",
            "Chờ duyệt trả"
        };

        private readonly DataContext _context;

        public BookInventoryService(DataContext context)
        {
            _context = context;
        }

        public async Task<BookInventorySnapshot?> GetSnapshotAsync(long bookId, CancellationToken ct = default)
        {
            var dict = await GetSnapshotsAsync(new[] { bookId }, ct);
            return dict.TryGetValue(bookId, out var snapshot) ? snapshot : null;
        }

        public async Task<Dictionary<long, BookInventorySnapshot>> GetSnapshotsAsync(
            IEnumerable<long> bookIds,
            CancellationToken ct = default)
        {
            var ids = bookIds.Distinct().ToList();
            if (ids.Count == 0)
            {
                return new Dictionary<long, BookInventorySnapshot>();
            }

            var books = await _context.Books
                .AsNoTracking()
                .Where(b => ids.Contains(b.BookID))
                .Select(b => new
                {
                    b.BookID,
                    b.BookCode,
                    b.Title,
                    b.Quantity,
                    b.AvailableQuantity,
                    b.IsActive
                })
                .ToListAsync(ct);

            if (books.Count == 0)
            {
                return new Dictionary<long, BookInventorySnapshot>();
            }

            var activeBorrowedCounts = await (
                from d in _context.BorrowDetails.AsNoTracking()
                join t in _context.BorrowTickets.AsNoTracking() on d.TicketID equals t.TicketID
                where ids.Contains(d.BookID)
                      && !d.IsReturned
                      && t.Status != null
                      && ActiveBorrowStatuses.Contains(t.Status)
                group d by d.BookID into g
                select new { BookID = g.Key, Count = g.Count() }
            ).ToDictionaryAsync(x => x.BookID, x => x.Count, ct);

            var pendingCounts = await (
                from d in _context.BorrowDetails.AsNoTracking()
                join t in _context.BorrowTickets.AsNoTracking() on d.TicketID equals t.TicketID
                where ids.Contains(d.BookID)
                      && !d.IsReturned
                      && t.Status == "Pending"
                group d by d.BookID into g
                select new { BookID = g.Key, Count = g.Count() }
            ).ToDictionaryAsync(x => x.BookID, x => x.Count, ct);

            var result = new Dictionary<long, BookInventorySnapshot>(books.Count);
            foreach (var b in books)
            {
                var borrowed = activeBorrowedCounts.GetValueOrDefault(b.BookID, 0);
                var pending = pendingCounts.GetValueOrDefault(b.BookID, 0);
                var computed = b.Quantity < 0 ? -1 : Math.Max(0, b.Quantity - borrowed);

                result[b.BookID] = new BookInventorySnapshot
                {
                    BookId = b.BookID,
                    BookCode = !string.IsNullOrWhiteSpace(b.BookCode) ? b.BookCode! : $"MS{b.BookID:D4}",
                    Title = b.Title ?? "(Không rõ tên)",
                    IsActive = b.IsActive == true,
                    TotalQuantity = b.Quantity,
                    StoredAvailableQuantity = b.AvailableQuantity,
                    ActualBorrowedCount = borrowed,
                    PendingCount = pending,
                    ComputedAvailableQuantity = computed
                };
            }

            return result;
        }

        /// <summary>
        /// Đồng bộ thuộc tính AvailableQuantity cho danh sách sách đang hiển thị;
        /// nếu phát hiện sai lệch giữa SQL và số tính toán thực tế thì cập nhật lại SQL.
        /// </summary>
        public async Task SynchronizeBooksAsync(IEnumerable<tblBook> books, CancellationToken ct = default)
        {
            var bookList = books.Where(b => b != null).ToList();
            if (bookList.Count == 0)
            {
                return;
            }

            var snapshots = await GetSnapshotsAsync(bookList.Select(b => b.BookID), ct);
            var mismatchedIds = new Dictionary<long, int>();

            foreach (var book in bookList)
            {
                if (!snapshots.TryGetValue(book.BookID, out var snap) || !snap.HasValidInventory)
                {
                    continue;
                }

                if (book.AvailableQuantity != snap.ComputedAvailableQuantity)
                {
                    book.AvailableQuantity = snap.ComputedAvailableQuantity;
                    mismatchedIds[book.BookID] = snap.ComputedAvailableQuantity;
                }
            }

            if (mismatchedIds.Count > 0)
            {
                var trackedToFix = await _context.Books
                    .Where(b => mismatchedIds.Keys.Contains(b.BookID))
                    .ToListAsync(ct);

                foreach (var item in trackedToFix)
                {
                    if (mismatchedIds.TryGetValue(item.BookID, out var realAvail))
                    {
                        item.AvailableQuantity = realAvail;
                    }
                }

                await _context.SaveChangesAsync(ct);
            }
        }

        /// <summary>
        /// Đồng bộ toàn bộ kho sách trong bảng tblBook (dùng cho Admin SyncInventory).
        /// </summary>
        public async Task<int> ReconcileAllAsync(CancellationToken ct = default)
        {
            var allBooks = await _context.Books.ToListAsync(ct);
            if (allBooks.Count == 0)
            {
                return 0;
            }

            var snapshots = await GetSnapshotsAsync(allBooks.Select(b => b.BookID), ct);
            int fixedCount = 0;

            foreach (var book in allBooks)
            {
                if (!snapshots.TryGetValue(book.BookID, out var snap) || !snap.HasValidInventory)
                {
                    continue;
                }

                if (book.AvailableQuantity != snap.ComputedAvailableQuantity)
                {
                    book.AvailableQuantity = snap.ComputedAvailableQuantity;
                    fixedCount++;
                }
            }

            if (fixedCount > 0)
            {
                await _context.SaveChangesAsync(ct);
            }

            return fixedCount;
        }
    }
}
