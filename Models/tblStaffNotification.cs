using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LibraryManagement.Models
{
    [Table("tblStaffNotification")]
    public class tblStaffNotification
    {
        [Key]
        public int NotificationID { get; set; }

        public int UserID { get; set; }

        [StringLength(200)]
        public string Title { get; set; } = string.Empty;

        [StringLength(1500)]
        public string Message { get; set; } = string.Empty;

        [StringLength(30)]
        public string Category { get; set; } = string.Empty;

        [StringLength(50)]
        public string NotificationType { get; set; } = string.Empty;

        [StringLength(120)]
        public string EventKey { get; set; } = string.Empty;

        public long? RelatedID { get; set; }

        [StringLength(300)]
        public string? ActionUrl { get; set; }

        public bool IsRead { get; set; }

        public DateTime? ReadAt { get; set; }

        public bool IsClosed { get; set; }

        public bool IsDeleted { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.Now;

        public DateTime UpdatedAt { get; set; } = DateTime.Now;
    }
}
