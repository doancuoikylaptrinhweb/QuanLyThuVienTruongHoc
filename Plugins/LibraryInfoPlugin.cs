using System.ComponentModel;
using System.Text;
using LibraryManagement.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.SemanticKernel;

namespace LibraryManagement.Plugins
{
    public class LibraryInfoPlugin
    {
        private readonly DataContext _db;
        private readonly IHttpContextAccessor _http;
        private readonly ILogger<LibraryInfoPlugin> _log;

        public LibraryInfoPlugin(DataContext db, IHttpContextAccessor http, ILogger<LibraryInfoPlugin> log)
        {
            _db = db;
            _http = http;
            _log = log;
        }

        [KernelFunction("get_library_rules")]
        [Description("Tra cứu nhanh nội quy mượn trả, thời hạn mượn, giới hạn số cuốn, điều kiện mượn và quy định quá hạn của thư viện.")]
        public Task<string> GetLibraryRulesAsync()
        {
            _log.LogInformation("Tool LibraryInfo.get_library_rules");
            return Task.FromResult(
                "Nội quy thư viện trường học:\n" +
                "- Số lượng mượn tối đa: 3 cuốn sách cùng một thời điểm (bao gồm cả phiếu chờ duyệt và đang mượn).\n" +
                "- Thời hạn mượn: 14 ngày kể từ khi thủ thư phê duyệt phiếu mượn.\n" +
                "- Không được mượn trùng cuốn sách đang mượn hoặc đang chờ duyệt.\n" +
                "- Khi có sách quá hạn chưa trả hoặc tài khoản bị khóa, hệ thống tạm khóa quyền đăng ký mượn thêm sách mới.\n" +
                "- Mức cảnh báo quá hạn: 1-3 ngày (Nhắc nhở), 4-7 ngày (Cảnh báo), trên 7 ngày (Nghiêm trọng).\n" +
                "- Xem trang nội quy đầy đủ tại: /Home/Rules"
            );
        }

        [KernelFunction("get_website_guide")]
        [Description("Hướng dẫn cách sử dụng các chức năng trên website thư viện (đăng ký, đăng nhập, tìm sách, mượn/trả trực tuyến, xem hồ sơ & quá hạn).")]
        public Task<string> GetWebsiteGuideAsync(
            [Description("Chủ đề cần hướng dẫn (VD: 'mượn sách', 'trả sách', 'đăng ký', 'tra cứu').")] string? topic = null)
        {
            _log.LogInformation("Tool LibraryInfo.get_website_guide: topic='{Topic}'", topic);
            return Task.FromResult(
                "Hướng dẫn sử dụng Website Thư viện Số:\n" +
                "1. Đăng ký / Đăng nhập: Chọn nút Đăng Ký hoặc Đăng Nhập ở góc trên bên phải (/Auth/Register, /Auth/Login).\n" +
                "2. Tìm & xem sách: Dùng ô tìm kiếm hoặc vào mục Tra cứu sách (/Lookup) để lọc theo thể loại, tác giả, nhà xuất bản.\n" +
                "3. Đăng ký mượn trực tuyến: Vào trang Chi tiết sách -> bấm 'Đăng Ký Mượn Sách' để tạo phiếu Chờ duyệt (Pending). Khi Thủ thư duyệt, sách sẽ chuyển sang Đang mượn.\n" +
                "4. Trả sách & theo dõi quá hạn: Vào 'Hồ sơ & Phiếu mượn' (/Profile) hoặc 'Sách quá hạn chưa trả' (/OverdueBooks) để gửi yêu cầu trả sách rồi mang sách tới quầy nhận mã trả PT.\n" +
                "5. Tra cứu phiếu nhanh: Vào mục Tra cứu phiếu (/Borrow/Lookup) nhập mã PM..., PT... hoặc mã bạn đọc DG..."
            );
        }

        [KernelFunction("get_library_statistics")]
        [Description("Thống kê tổng quan số lượng đầu sách, bản sách, độc giả, phiếu đang mượn, quá hạn, chờ duyệt. CHỈ dành cho Quản trị viên (Admin) hoặc Thủ thư (Librarian).")]
        public async Task<string> GetLibraryStatisticsAsync(CancellationToken ct = default)
        {
            var user = _http.HttpContext?.User;
            bool isStaff = user?.Identity?.IsAuthenticated == true &&
                           (user.IsInRole("Admin") || user.IsInRole("Librarian"));

            _log.LogInformation("Tool LibraryInfo.get_library_statistics: isStaff={IsStaff}", isStaff);

            if (!isStaff)
                return "Chức năng thống kê quản trị chỉ dành cho Thủ thư và Quản trị viên đã đăng nhập.";

            int totalTitles = await _db.Books.CountAsync(b => b.IsActive == true, ct);
            int totalCopies = await _db.Books.Where(b => b.IsActive == true).SumAsync(b => (int?)b.Quantity ?? 0, ct);
            int availableCopies = await _db.Books.Where(b => b.IsActive == true).SumAsync(b => (int?)b.AvailableQuantity ?? 0, ct);
            int totalReaders = await _db.Users.CountAsync(u => u.Role == "Reader", ct);
            int activeTickets = await _db.BorrowTickets.CountAsync(t => t.Status == "Đang mượn" || t.Status == "Trả một phần" || t.Status == "Quá hạn", ct);
            int pendingTickets = await _db.BorrowTickets.CountAsync(t => t.Status == "Pending", ct);
            DateTime today = DateTime.Today;
            int overdueTickets = await _db.BorrowTickets.CountAsync(t =>
                t.Status != "Đã trả" && t.Status != "Từ chối" && t.Status != "Đã hủy" && t.Status != "Pending" && t.DueDate < today, ct);

            var sb = new StringBuilder();
            sb.AppendLine("Thống kê thư viện theo thời gian thực từ SQL Server:");
            sb.AppendLine($"- Tổng số đầu sách đang lưu hành: {totalTitles}");
            sb.AppendLine($"- Tổng số bản sách: {totalCopies} (còn trên kệ: {availableCopies})");
            sb.AppendLine($"- Tổng số tài khoản độc giả: {totalReaders}");
            sb.AppendLine($"- Phiếu đang mượn: {activeTickets}");
            sb.AppendLine($"- Phiếu quá hạn chưa trả: {overdueTickets}");
            sb.AppendLine($"- Yêu cầu mượn đang chờ duyệt: {pendingTickets}");
            return sb.ToString();
        }
    }
}
