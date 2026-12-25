using LibraryManagement.Models;
using Microsoft.Extensions.Configuration;

namespace LibraryManagement.Services
{
    /// <summary>
    /// Dịch vụ dùng chung để tính tiền phạt quá hạn và xác định trạng thái tổng hợp của phiếu mượn.
    /// Đảm bảo mọi luồng trả sách và báo mất/hỏng dùng cùng một công thức và nguồn cấu hình duy nhất.
    /// </summary>
    public class FineService
    {
        public const decimal DefaultOverdueFinePerDay = 2000m;

        public decimal OverdueFinePerDay { get; }

        public FineService(IConfiguration configuration)
        {
            var configured = configuration.GetValue<decimal?>("LibraryInfo:OverdueFinePerDay");
            OverdueFinePerDay = configured.HasValue && configured.Value >= 0
                ? configured.Value
                : DefaultOverdueFinePerDay;
        }

        public DateTime GetEffectiveDueDate(tblBorrowDetail detail, tblBorrowTicket ticket)
        {
            return detail.DueDate ?? ticket.DueDate;
        }

        public int CalculateOverdueDays(DateTime dueDate, DateTime returnDate)
        {
            if (dueDate == default)
            {
                return 0;
            }
            return Math.Max(0, (returnDate.Date - dueDate.Date).Days);
        }

        public decimal CalculateOverdueFine(DateTime dueDate, DateTime returnDate)
        {
            return CalculateOverdueDays(dueDate, returnDate) * OverdueFinePerDay;
        }

        public string ResolveTicketStatus(IReadOnlyCollection<tblBorrowDetail> details, string? fallbackStatus = null)
        {
            if (details == null || details.Count == 0)
            {
                return fallbackStatus ?? "Đang mượn";
            }

            bool anyOpen = details.Any(d => !d.IsReturned);
            bool anyProcessed = details.Any(d => d.IsReturned);

            if (anyOpen)
            {
                return anyProcessed ? "Trả một phần" : (fallbackStatus ?? "Đang mượn");
            }

            bool allReturnedNormal = details.All(d => (d.EffectiveReturnStatus ?? "Returned") == "Returned");
            if (allReturnedNormal)
            {
                return "Đã trả";
            }

            bool allLost = details.All(d => d.EffectiveReturnStatus == "Lost");
            if (allLost)
            {
                return "Mất";
            }

            bool allDamaged = details.All(d => d.EffectiveReturnStatus == "Damaged");
            if (allDamaged)
            {
                return "Hỏng";
            }

            return "Hoàn tất (Có mất/hỏng)";
        }

        public static string GetReturnStatusDisplayText(tblBorrowDetail detail)
        {
            return detail.EffectiveReturnStatus switch
            {
                "Returned" => "Đã trả",
                "Lost" => "Mất",
                "Damaged" => "Hỏng",
                _ => "Đang mượn"
            };
        }

        public static string GetPaymentStatusDisplayText(tblBorrowDetail detail)
        {
            return detail.EffectivePaymentStatus switch
            {
                "Paid" => "Đã nộp",
                "Unpaid" => "Chưa nộp",
                _ => "Không có"
            };
        }
    }
}
