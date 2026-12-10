using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LibraryManagement.Models
{
    /// <summary>
    /// Nhật ký mọi thao tác ghi dữ liệu thực hiện qua Chatbot (kể cả bị từ chối / thất bại).
    /// </summary>
    [Table("tblChatAudit")]
    public class tblChatAudit
    {
        [Key]
        public int AuditID { get; set; }
        public int? UserID { get; set; }
        public string? UserName { get; set; }
        public string? Role { get; set; }
        public string? RawMessage { get; set; }   // Câu lệnh người dùng đã gõ
        public string? Action { get; set; }       // addBook, editBook, deleteBook...
        public string? Target { get; set; }       // Mã sách / mã phiếu / tên đối tượng
        public string? Result { get; set; }       // Kết quả dạng text thuần
        public bool Success { get; set; }
        public DateTime CreatedDate { get; set; } = DateTime.Now;
    }
}
