using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LibraryManagement.Models
{
    [Table("tblBorrowExtension")]
    public class tblBorrowExtension
    {
        [Key]
        public int ExtensionID { get; set; }

        public int TicketID { get; set; }

        /// <summary>ID chi tiết phiếu mượn (NULL nếu gia hạn toàn bộ phiếu).</summary>
        public int? DetailID { get; set; }

        /// <summary>ID sách tương ứng khi gia hạn từng cuốn.</summary>
        public long? BookID { get; set; }

        /// <summary>Loại gia hạn: "Online" (độc giả/chatbot) hoặc "Admin" (thủ công bởi quản trị/thủ thư).</summary>
        [StringLength(20)]
        public string ExtensionType { get; set; } = "Online";

        public DateTime OldDueDate { get; set; }

        public DateTime NewDueDate { get; set; }

        public int DaysAdded { get; set; }

        public int? PerformedByUserID { get; set; }

        [StringLength(100)]
        public string? PerformedByName { get; set; }

        [StringLength(500)]
        public string? Reason { get; set; }

        public DateTime CreatedDate { get; set; } = DateTime.Now;
    }
}
