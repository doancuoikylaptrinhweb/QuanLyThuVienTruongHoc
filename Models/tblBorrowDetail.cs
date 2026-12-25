using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LibraryManagement.Models
{
    [Table("tblBorrowDetail")]
    public class tblBorrowDetail
    {
        [Key]
        public int DetailID { get; set; }
        public int TicketID { get; set; }
        public long BookID { get; set; }
        public decimal FineAmount { get; set; } // Tiền phạt quá hạn
        public decimal CompensationAmount { get; set; } // Tiền bồi thường khi mất/hỏng
        public bool IsReturned { get; set; } = false; // Đã đóng lượt mượn (trả bình thường, mất hoặc hỏng)
        public string? ReturnStatus { get; set; } // NULL (đang mượn), "Returned", "Lost", "Damaged"
        public DateTime? DueDate { get; set; } // Hạn trả riêng cho từng cuốn (NULL = dùng tblBorrowTicket.DueDate)
        public DateTime? ReturnDate { get; set; } // Ngày xử lý trả / báo mất / báo hỏng
        public string? Note { get; set; } // Tình trạng sách khi trả hoặc ghi chú mất/hỏng
        public string? FinePaymentStatus { get; set; } // NULL (không phát sinh), "Unpaid", "Paid"
        public DateTime? FinePaidDate { get; set; }
        public int? FineCollectedByUserID { get; set; }
        public string? FineCollectedByName { get; set; }
        public int? ProcessedByUserID { get; set; }
        public string? ProcessedByName { get; set; }

        [NotMapped]
        public string? EffectiveReturnStatus => !IsReturned
            ? null
            : (string.IsNullOrWhiteSpace(ReturnStatus) ? "Returned" : ReturnStatus);

        [NotMapped]
        public decimal TotalCharge => FineAmount + CompensationAmount;

        [NotMapped]
        public string? EffectivePaymentStatus => TotalCharge <= 0
            ? null
            : (string.IsNullOrWhiteSpace(FinePaymentStatus) ? "Unpaid" : FinePaymentStatus);
    }
}