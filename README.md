# QuanLyThuVienTruongHoc — Hệ Thống Quản Lý Thư Viện Số Trường Học

Ứng dụng web quản lý thư viện trường học xây dựng bằng **ASP.NET Core MVC (.NET 10)**, **Entity Framework Core** và **SQL Server**, tích hợp **Chatbot AI Hybrid RAG + Function Calling** chạy cục bộ qua **Ollama** và **Microsoft Semantic Kernel**.

---

## 1. Giới thiệu

Hệ thống hỗ trợ toàn bộ quy trình mượn – trả sách trực tuyến và quản lý kho sách trong trường học, phân tách rõ 3 vai trò:
- **Reader (Độc giả)**: tra cứu sách, đăng ký mượn trực tuyến, theo dõi phiếu mượn, hủy yêu cầu chờ duyệt, gửi yêu cầu trả sách, xem thông báo quá hạn và tiền phạt/bồi thường.
- **Librarian (Thủ thư)**: quản lý sách, tác giả, thể loại, nhà xuất bản, duyệt/từ chối yêu cầu mượn, xác nhận trả sách, gia hạn thủ công, báo mất/hỏng, xác nhận thu tiền phạt, gửi nhắc nhở quá hạn.
- **Admin (Quản trị viên)**: toàn bộ quyền của Thủ thư cùng quản lý tài khoản người dùng, phân quyền và quản lý chỉ mục tri thức RAG.

---

## 2. Chức năng đã triển khai (theo mã nguồn thực tế)

### Khu vực Độc giả / Công khai
- **Trang chủ & tra cứu sách** (`HomeController`):
  - Danh sách sách nổi bật có phân trang (`/`, `/Lookup`).
  - Xem chi tiết sách kèm vị trí lưu trữ (`Tầng - Kệ`), số lượng khả dụng và mô tả/giới thiệu.
  - Trang Nội quy thư viện (`/Rules`) hiển thị mức phạt quá hạn cấu hình trong `appsettings.json` (mặc định `2.000 VNĐ/ngày/cuốn`) và quy định bảo quản.
  - Trang Giới thiệu và tra cứu phiếu mượn công khai.
- **Tài khoản & xác thực** (`AuthController`, Cookie Authentication):
  - Đăng ký tài khoản độc giả, đăng nhập, đăng xuất.
  - Đổi mật khẩu (dùng `Utilities/PasswordSecurity`, tự đăng xuất sau khi đổi).
  - Cập nhật thông tin cá nhân (**Họ tên** và **Email**) tại `/Profile`, tự cập nhật lại Cookie đăng nhập.
- **Mượn – trả & theo dõi cá nhân** (`BorrowRequestController`):
  - Đăng ký mượn sách trực tuyến (trạng thái ban đầu `Pending`, chưa trừ kho cho đến khi được duyệt, tối đa 3 cuốn/phiếu).
  - Hủy yêu cầu mượn đang ở trạng thái `Pending` tại `/BorrowRequest/MyRequests` (chuyển sang `Đã hủy`, giữ lịch sử, không ảnh hưởng tồn kho).
  - Gửi yêu cầu trả sách (`Chờ duyệt trả`).
  - Trang Hồ sơ `/Profile` hiển thị lịch sử mượn trả, danh sách sách quá hạn chưa trả, tiền phạt quá hạn từng cuốn, tiền bồi thường mất/hỏng, tổng tiền chưa nộp và trạng thái `Chưa nộp` / `Đã nộp`.
- **Thông báo độc giả** (`NotificationController`):
  - Nhận cảnh báo sách quá hạn từ Admin/Thủ thư và đánh dấu đã đọc.
- **Chatbot AI Hybrid RAG + Function Calling** (`ChatController`, `AgentChatService`):
  - Tra cứu sách theo tên, mã sách, tác giả, thể loại và kiểm tra tồn kho theo thời gian thực từ SQL Server.
  - Tra cứu thông tin phiếu mượn cá nhân, hạn trả, sách quá hạn của đúng tài khoản đang đăng nhập (xác thực qua `ClaimsPrincipal`).
  - Tra cứu nội quy, quy định, hướng dẫn sử dụng thư viện từ cơ sở tri thức RAG (`tblKnowledgeChunk`).
  - Trả lời nhanh FAQ (giờ mở cửa, địa chỉ, hotline, email) từ cấu hình `LibraryInfo` trong `appsettings.json`.
  - Hỗ trợ nhận diện đa ý định trong cùng một câu hỏi.
  - *Lưu ý*: Chatbot **chỉ tra cứu và hướng dẫn**, không thực hiện nghiệp vụ gia hạn hay trả sách trực tiếp qua hội thoại.

### Khu vực Quản trị (`/Admin`)
- **Trang tổng quan & thống kê** (`Areas/Admin/Controllers/HomeController.cs`):
  - Thống kê đầu sách/bản sách, sách đang mượn, quá hạn, yêu cầu chờ duyệt; biểu đồ xu hướng mượn – trả và cơ cấu thể loại từ SQL Server.
- **Quản lý danh mục & kho sách**:
  - `BookController`: thêm/sửa/xóa mềm sách, chọn vị trí lưu trữ theo **Tầng & Kệ** (`Floor`, `ShelfCode`), đồng bộ tồn kho qua `BookInventoryService`, tích hợp `elFinder.NetCore` quản lý tệp tải lên (`/files` ánh xạ tới thư mục `uploads/`).
  - `CategoryController`, `AuthorController`, `PublisherController`: CRUD và trạng thái hoạt động (`IsActive`).
- **Quản lý mượn – trả & vi phạm** (`BorrowController`):
  - Lập phiếu mượn mới tại quầy (transaction nguyên tử trừ `AvailableQuantity`).
  - Duyệt/từ chối yêu cầu mượn (`PendingRequests`, `ApproveRequest`, `RejectRequest`).
  - Hoàn kho từng cuốn (`ReturnBookItem`), hoàn kho toàn bộ (`ReturnTicket`, `ReturnBook`) và duyệt trả (`ApproveReturn`).
  - Gia hạn thủ công cho Admin (`ExtendTicket`, `ExtendBookItem`, lưu lịch sử vào `tblBorrowExtension`).
  - **Phạt quá hạn** (`FineService`): tự động tính theo `BorrowDetail.DueDate ?? BorrowTicket.DueDate`, mức phạt cấu hình ở `LibraryInfo:OverdueFinePerDay` (mặc định `2.000 VNĐ/ngày/cuốn`), lưu trạng thái `Unpaid` / `Paid`.
  - **Xác nhận đã thu tiền phạt/bồi thường** thủ công (`ConfirmFinePayment`), lưu thời gian và tài khoản Admin thực hiện, chống xác nhận trùng.
  - **Báo mất / Báo hỏng sách** (`ReportLostOrDamaged`): ghi nhận riêng trạng thái `Lost` / `Damaged` (không nhầm với `Returned`), giảm `Quantity` đi 1, không tăng `AvailableQuantity`, lưu ghi chú và tiền bồi thường trong transaction.
  - Hiển thị trạng thái tổng hợp của phiếu: `Đã trả`, `Mất`, `Hỏng`, `Hoàn tất (Có mất/hỏng)`, `Trả một phần`, `Đã hủy`, `Từ chối`, `Pending`, `Chờ duyệt trả`, `Đang mượn`.
- **Cảnh báo quá hạn** (`OverdueWarningController`):
  - Liệt kê sách quá hạn và gửi nhắc nhở vào bảng thông báo độc giả.
- **Quản lý người dùng** (`UserController`):
  - Tạo, sửa, khóa/mở khóa, phân quyền và kiểm tra ràng buộc trước khi xóa.
- **Quản lý chỉ mục RAG** (`RagController`):
  - Lập chỉ mục tài liệu/sách vào bảng `tblKnowledgeChunk` sử dụng model embedding cấu hình trong `appsettings.json`.

> **Chưa triển khai:** Thanh toán trực tuyến (VNPay/MoMo...), gửi email tự động, đăng nhập Google OAuth.

---

## 3. Công nghệ sử dụng

- **Backend**: ASP.NET Core MVC, **.NET 10** (`net10.0`)
- **ORM & CSDL**: `Microsoft.EntityFrameworkCore.SqlServer` `10.0.14`, **SQL Server**
- **AI / RAG**:
  - `Microsoft.SemanticKernel` `1.83.0`
  - **Ollama** (OpenAI-compatible endpoint tại `http://localhost:11434/v1`)
  - Vector embedding lưu trong SQL Server (`tblKnowledgeChunk`)
- **Thư viện khác trong `LibraryManagement.csproj`**:
  - `elFinder.NetCore` `1.7.1`
  - `PagedList.Core.Mvc` `3.0.0`
  - `SlugGenerator` `2.0.2`
  - `Microsoft.VisualStudio.Web.CodeGeneration.Design` `10.0.2`
- **Xác thực**: Cookie Authentication (`LibraryManagement.AuthCookie`) + `ClaimsPrincipal`

---

## 4. Yêu cầu cài đặt

- **.NET SDK 10.0**
- **SQL Server** (SQL Server 2019/2022 hoặc SQL Server Express / LocalDB)
- **SQL Server Management Studio (SSMS)** hoặc Azure Data Studio để chạy file `.sql`
- **Ollama** (chỉ bắt buộc khi sử dụng Chatbot AI và lập chỉ mục RAG; các chức năng quản lý thư viện khác vẫn chạy bình thường nếu chưa bật Ollama)

---

## 5. Cách tạo database (`LibraryDB`)

Trong thư mục gốc của dự án có các file SQL sau:
- `LibraryDB-main.sql`: tạo database `LibraryDB` và **cấu trúc các bảng chính**.
- `LibraryDB.sql`: **dữ liệu mẫu đầy đủ mới nhất** (`INSERT INTO ...`, không chứa lệnh tạo bảng).
- `update_library_codes.sql`: script phụ dùng để cập nhật/chuẩn hóa mã định danh (`UserCode`, `BookCode`, `TicketCode`, `ReturnCode`) nếu cần cho dữ liệu cũ.
- `init_admin.sql`: tạo/cập nhật tài khoản `admin` (`Admin`) và `thuthu01` (`Librarian`).

### Thứ tự chạy khuyến nghị
1. Mở SSMS, kết nối SQL Server của bạn.
2. Mở và chạy **`LibraryDB-main.sql`** để tạo database `LibraryDB` và schema.
   - *Lưu ý*: Dòng 7 và 9 của `LibraryDB-main.sql` chứa đường dẫn file `.mdf`/`.ldf` mặc định của `MSSQL16.MSSQLSERVER`. Nếu máy bạn dùng phiên bản hoặc đường dẫn khác, hãy sửa lại đường dẫn `FILENAME`, hoặc tạo trước database trống `CREATE DATABASE [LibraryDB];` rồi chỉ chạy phần tạo bảng (`USE [LibraryDB] ...`) trở xuống.
3. Mở và chạy **`LibraryDB.sql`** để nạp dữ liệu mẫu (thể loại, tác giả, sách, tài khoản...).
4. Khi chạy ứng dụng lần đầu, `Program.cs` sẽ **tự động bổ sung** các cột và bảng mới nếu chưa tồn tại (`tblBorrowExtension`, `tblOverdueWarning`, `tblReaderNotification`, `tblStaffNotification`, `tblChatAudit`, `tblKnowledgeChunk`, và các cột mở rộng của `tblUser`, `tblBook`, `tblBorrowTicket`, `tblBorrowDetail`, `tblAuthor`, `tblPublisher`).

---

## 6. Sửa chuỗi kết nối (`appsettings.json`)

Mở file `appsettings.json` tại thư mục gốc và sửa `ConnectionStrings:DefaultConnection` theo tên instance SQL Server trên máy bạn:

```json
{
  "ConnectionStrings": {
    "DefaultConnection": "Data Source=TEN_MAY_HOAC_INSTANCE;Initial Catalog=LibraryDB;Integrated Security=True;TrustServerCertificate=True"
  }
}
```

Nếu dùng tài khoản SQL Authentication thay vì Windows Authentication:

```json
"DefaultConnection": "Server=localhost;Database=LibraryDB;User Id=sa;Password=MAT_KHAU;TrustServerCertificate=True"
```

Các thông số thư viện và mức phạt quá hạn cũng có thể chỉnh trực tiếp trong mục `LibraryInfo`:

```json
"LibraryInfo": {
  "Name": "Thư viện Số Trường học",
  "OpeningHours": "07:30 đến 21:00, từ Thứ 2 đến Thứ 7",
  "Address": "Tòa nhà Trung Tâm Thông tin & Thư viện (Quầy Thủ thư tại Tầng 1)",
  "Hotline": "(024) 3822-0801",
  "Email": "thuvien@truonghoc.edu.vn",
  "OverdueFinePerDay": 2000
}
```

---

## 7. Cài đặt Ollama và các model trong `appsettings.json`

Theo cấu hình thực tế trong `appsettings.json`:

```json
"AI": {
  "ModelId": "qwen2.5:7b",
  "Endpoint": "http://localhost:11434/v1",
  "TimeoutSeconds": 30,
  "MaxToolCallsPerTurn": 3
},
"Rag": {
  "EmbeddingEndpoint": "http://localhost:11434/v1",
  "EmbeddingApiKey": "",
  "EmbeddingModel": "bge-m3",
  "EmbeddingBatchSize": 16,
  "EmbeddingDelayMs": 0,
  "EmbeddingTimeoutSeconds": 15,
  "ChunkSize": 800,
  "ChunkOverlap": 150,
  "MinScore": 0.38,
  "TopK": 6
}
```

### Các bước cài đặt
1. Tải và cài đặt Ollama từ https://ollama.com/download.
2. Mở terminal và tải đúng 2 model được cấu hình trong `appsettings.json`:
   ```bash
   ollama pull qwen2.5:7b
   ollama pull bge-m3
   ```
3. Đảm bảo Ollama đang chạy tại `http://localhost:11434` (kiểm tra nhanh bằng `ollama list`).
4. Sau khi chạy web và đăng nhập quyền `Admin`, truy cập **`/Admin/Rag`** để lập chỉ mục (index) dữ liệu sách và tài liệu vào bảng `tblKnowledgeChunk` để Chatbot RAG hoạt động.

---

## 8. Lệnh chạy dự án

Từ thư mục gốc `QuanLyThuVienTruongHoc`:

```bash
# Khôi phục gói NuGet (nếu chưa có)
dotnet restore

# Build dự án
dotnet build

# Chạy ứng dụng
dotnet run
```

Theo `Properties/launchSettings.json`:
- HTTP: `http://localhost:5252`
- HTTPS: `https://localhost:7275`
- Trang đăng nhập độc giả: `/Auth/Login`
- Trang đăng nhập quản trị: `/Admin/Login`

> Nếu gặp lỗi không tìm thấy thư mục `uploads` khi khởi động, hãy tạo thư mục `uploads` tại thư mục gốc dự án.

---

## 9. Cách tạo tài khoản demo

Có 2 cách thực tế trong mã nguồn:

### Cách 1: Tự động qua `DevelopmentDataSeeder` (khi chạy môi trường `Development`)
Trong `Program.cs`, khi `ASPNETCORE_ENVIRONMENT=Development` (hoặc đặt `"EnableDemoDataSeeder": true` trong cấu hình), `DevelopmentDataSeeder.SeedIfEmpty(db)` sẽ tự tạo dữ liệu mẫu **nếu bảng/vai trò tương ứng đang trống**:

| Vai trò | Tên đăng nhập | Mật khẩu | Mã |
|---|---|---|---|
| `Admin` | `admin` | `123456` | `AD0001` |
| `Reader` | `sinhvien01` | `123456` | `DG0001` |

### Cách 2: Chạy thủ công `init_admin.sql`
Nếu muốn tạo nhanh hoặc nâng quyền tài khoản quản trị & thủ thư trên `LibraryDB`, chạy file **`init_admin.sql`** trong SSMS. Script sẽ tạo/cập nhật:

| Vai trò | Tên đăng nhập | Mật khẩu |
|---|---|---|
| `Admin` | `admin` | `123456` |
| `Librarian` | `thuthu01` | `123456` |

> **Khuyến nghị bảo mật:** Tài khoản demo chỉ dùng cho môi trường học tập/kiểm thử. Hãy đổi mật khẩu ngay sau khi đăng nhập nếu triển khai ra ngoài máy cục bộ.
