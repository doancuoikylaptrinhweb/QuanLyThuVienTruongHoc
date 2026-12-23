using Microsoft.EntityFrameworkCore;

namespace LibraryManagement.Models
{
    public class DataContext : DbContext
    {
        public DataContext(DbContextOptions<DataContext> options) : base(options)
        {
        }

        public DbSet<tblCategory> Categories { get; set; }
        public DbSet<tblAuthor> Authors { get; set; }
        public DbSet<tblPublisher> Publishers { get; set; }
        public DbSet<tblBook> Books { get; set; }
        public DbSet<tblUser> Users { get; set; }
        public DbSet<tblBorrowTicket> BorrowTickets { get; set; }
        public DbSet<tblBorrowDetail> BorrowDetails { get; set; }
        public DbSet<tblBorrowExtension> BorrowExtensions { get; set; }
        public DbSet<tblAdminMenu> AdminMenus { get; set; }
        public DbSet<tblOverdueWarning> OverdueWarnings { get; set; }
        public DbSet<tblReaderNotification> ReaderNotifications { get; set; }

        public DbSet<tblStaffNotification> StaffNotifications { get; set; }
        public DbSet<tblChatAudit> ChatAudits { get; set; }
        public DbSet<tblKnowledgeChunk> KnowledgeChunks { get; set; }
    }
}