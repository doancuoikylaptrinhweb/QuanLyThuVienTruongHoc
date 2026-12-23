using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LibraryManagement.Models
{
    [Table("tblBook")]
    public class tblBook
    {
        [Key]
        public long BookID { get; set; }
        public string? BookCode { get; set; } // Mã sách: MS0001, MS0002...
        public string? Title { get; set; }
        public int CategoryID { get; set; }
        public int AuthorID { get; set; }
        public virtual tblAuthor? Author { get; set; }
        public int PublisherID { get; set; }
        public int PublishYear { get; set; }
        public int Quantity { get; set; }
        public int AvailableQuantity { get; set; }
        [StringLength(50)]
        public string? Floor { get; set; } // Vị trí tầng: Tầng 1, Tầng 2, Tầng 3...
        [StringLength(30)]
        public string? ShelfCode { get; set; } // Mã kệ sách: A1, B2, C4...
        public string? Images { get; set; }
        [Column(TypeName = "nvarchar(MAX)")]
        public string? Summary { get; set; }
        public string? Contents { get; set; }
        public int PostOrder { get; set; }
        public DateTime? CreatedDate { get; set; }
        public bool? IsActive { get; set; }

        // Mã sách hiển thị chuẩn hóa
        [NotMapped]
        public string Code => !string.IsNullOrWhiteSpace(BookCode)
            ? BookCode
            : $"MS{BookID:D4}";

        // Tiêu đề sách kèm mã sách
        [NotMapped]
        public string DisplayTitle => $"[{Code}] {Title}";

        // Vị trí lưu trữ hiển thị chuẩn hóa: "Tầng 2 - Kệ C4"
        [NotMapped]
        public string DisplayLocation
        {
            get
            {
                bool hasFloor = !string.IsNullOrWhiteSpace(Floor);
                bool hasShelf = !string.IsNullOrWhiteSpace(ShelfCode);
                if (hasFloor && hasShelf) return $"{Floor!.Trim()} - Kệ {ShelfCode!.Trim()}";
                if (hasFloor) return Floor!.Trim();
                if (hasShelf) return $"Kệ {ShelfCode!.Trim()}";
                return "Chưa cập nhật vị trí";
            }
        }
    }
}