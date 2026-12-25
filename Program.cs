using LibraryManagement.Models;
using LibraryManagement.Utilities;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.SemanticKernel;
using System.IO;

var builder = WebApplication.CreateBuilder(args);
var connection = builder.Configuration.GetConnectionString("DefaultConnection");
builder.Services.AddDbContext<DataContext>(options => options.UseSqlServer(connection));

// Cung cấp HttpContextAccessor để truy cập Cookie Claims an toàn
builder.Services.AddHttpContextAccessor();

// Chatbot quản trị: bộ nhớ đệm giữ lệnh chờ xác nhận + dịch vụ xử lý lệnh
builder.Services.AddMemoryCache();
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromMinutes(30);
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
});
builder.Services.AddScoped<LibraryManagement.Services.ChatCommandService>();

// ===== TH13 & TH14: Hybrid RAG + Semantic Kernel Function Calling =====
builder.Services.Configure<LibraryManagement.Services.RagOptions>(builder.Configuration.GetSection("Rag"));
builder.Services.AddHttpClient<LibraryManagement.Services.EmbeddingClient>();
builder.Services.AddScoped<LibraryManagement.Services.DocumentIndexer>();
builder.Services.AddScoped<LibraryManagement.Services.DocumentRetriever>();

// Đăng ký Semantic Kernel & ChatCompletion (hỗ trợ cả Ollama cục bộ và Gemini API)
var aiModelId = builder.Configuration["AI:ModelId"] ?? "qwen2.5:7b";
var aiEndpoint = new Uri(builder.Configuration["AI:Endpoint"] ?? "http://localhost:11434/v1");
var aiApiKey = builder.Configuration["AI:ApiKey"];
if (string.IsNullOrWhiteSpace(aiApiKey))
{
    aiApiKey = "ollama";
}

builder.Services.AddOpenAIChatCompletion(
    modelId: aiModelId,
    endpoint: aiEndpoint,
    apiKey: aiApiKey
);
builder.Services.AddTransient<Kernel>(sp => new Kernel(sp));

builder.Services.AddSingleton<LibraryManagement.Services.ChatIntentClassifier>();
builder.Services.AddScoped<LibraryManagement.Services.BookInventoryService>();
builder.Services.AddScoped<LibraryManagement.Services.PersonalBorrowService>();
builder.Services.AddScoped<LibraryManagement.Services.BorrowExtensionService>();
builder.Services.AddScoped<LibraryManagement.Services.FineService>();
builder.Services.AddScoped<LibraryManagement.Services.ChatErrorHandler>();
builder.Services.AddScoped<LibraryManagement.Plugins.BookPlugin>();
builder.Services.AddScoped<LibraryManagement.Plugins.BorrowPlugin>();
builder.Services.AddScoped<LibraryManagement.Plugins.LibraryInfoPlugin>();
builder.Services.AddScoped<LibraryManagement.Plugins.RagPlugin>();
builder.Services.AddScoped<LibraryManagement.Services.AgentChatService>();

// Cấu hình Cookie Authentication & Phân quyền
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "LibraryManagement.AuthCookie";
        options.LoginPath = "/Admin/Login";
        options.LogoutPath = "/Admin/Home/Logout";
        options.AccessDeniedPath = "/Admin/Login/AccessDenied";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
    });

builder.Services.AddAuthorization();

// Add services to the container.
builder.Services.AddControllersWithViews();

var app = builder.Build();

// Cấu hình HttpContextAccessor cho helper Functions
Functions.Configure(app.Services.GetRequiredService<IHttpContextAccessor>());

// Tự động kiểm tra & bổ sung các cột mã định danh nếu chưa có trong CSDL
try
{
    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<DataContext>();
        db.Database.ExecuteSqlRaw(@"
            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblUser') AND name = 'UserCode')
                ALTER TABLE [dbo].[tblUser] ADD [UserCode] NVARCHAR(30) NULL;

            IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblUser') AND name = 'Password' AND max_length < 500 AND max_length > 0)
                ALTER TABLE [dbo].[tblUser] ALTER COLUMN [Password] NVARCHAR(255) NOT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBook') AND name = 'BookCode')
                ALTER TABLE [dbo].[tblBook] ADD [BookCode] NVARCHAR(30) NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBook') AND name = 'Floor')
                ALTER TABLE [dbo].[tblBook] ADD [Floor] NVARCHAR(50) NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBook') AND name = 'ShelfCode')
                ALTER TABLE [dbo].[tblBook] ADD [ShelfCode] NVARCHAR(30) NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowTicket') AND name = 'TicketCode')
                ALTER TABLE [dbo].[tblBorrowTicket] ADD [TicketCode] NVARCHAR(30) NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowTicket') AND name = 'ReturnCode')
                ALTER TABLE [dbo].[tblBorrowTicket] ADD [ReturnCode] NVARCHAR(30) NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowDetail') AND name = 'IsReturned')
                ALTER TABLE [dbo].[tblBorrowDetail] ADD [IsReturned] BIT NOT NULL DEFAULT 0;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowDetail') AND name = 'DueDate')
                ALTER TABLE [dbo].[tblBorrowDetail] ADD [DueDate] DATETIME NULL;

            IF OBJECT_ID('tblBorrowExtension', 'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[tblBorrowExtension] (
                    [ExtensionID] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [TicketID] INT NOT NULL,
                    [DetailID] INT NULL,
                    [BookID] BIGINT NULL,
                    [ExtensionType] NVARCHAR(20) NOT NULL DEFAULT N'Online',
                    [OldDueDate] DATETIME NOT NULL,
                    [NewDueDate] DATETIME NOT NULL,
                    [DaysAdded] INT NOT NULL,
                    [PerformedByUserID] INT NULL,
                    [PerformedByName] NVARCHAR(100) NULL,
                    [Reason] NVARCHAR(500) NULL,
                    [CreatedDate] DATETIME NOT NULL DEFAULT GETDATE()
                );
                CREATE INDEX [IX_tblBorrowExtension_TicketID] ON [dbo].[tblBorrowExtension] ([TicketID]);
            END

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowDetail') AND name = 'ReturnDate')
                ALTER TABLE [dbo].[tblBorrowDetail] ADD [ReturnDate] DATETIME NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowDetail') AND name = 'Note')
                ALTER TABLE [dbo].[tblBorrowDetail] ADD [Note] NVARCHAR(255) NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowDetail') AND name = 'ReturnStatus')
                ALTER TABLE [dbo].[tblBorrowDetail] ADD [ReturnStatus] NVARCHAR(30) NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowDetail') AND name = 'CompensationAmount')
                ALTER TABLE [dbo].[tblBorrowDetail] ADD [CompensationAmount] DECIMAL(18,2) NOT NULL DEFAULT 0;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowDetail') AND name = 'FinePaymentStatus')
                ALTER TABLE [dbo].[tblBorrowDetail] ADD [FinePaymentStatus] NVARCHAR(20) NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowDetail') AND name = 'FinePaidDate')
                ALTER TABLE [dbo].[tblBorrowDetail] ADD [FinePaidDate] DATETIME NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowDetail') AND name = 'FineCollectedByUserID')
                ALTER TABLE [dbo].[tblBorrowDetail] ADD [FineCollectedByUserID] INT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowDetail') AND name = 'FineCollectedByName')
                ALTER TABLE [dbo].[tblBorrowDetail] ADD [FineCollectedByName] NVARCHAR(100) NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowDetail') AND name = 'ProcessedByUserID')
                ALTER TABLE [dbo].[tblBorrowDetail] ADD [ProcessedByUserID] INT NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblBorrowDetail') AND name = 'ProcessedByName')
                ALTER TABLE [dbo].[tblBorrowDetail] ADD [ProcessedByName] NVARCHAR(100) NULL;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblPublisher') AND name = 'IsActive')
                ALTER TABLE [dbo].[tblPublisher] ADD [IsActive] BIT NOT NULL DEFAULT 1;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblAuthor') AND name = 'IsActive')
                ALTER TABLE [dbo].[tblAuthor] ADD [IsActive] BIT NOT NULL DEFAULT 1;

            IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID('tblAuthor') AND name = 'Bio')
                ALTER TABLE [dbo].[tblAuthor] ADD [Bio] NVARCHAR(500) NULL;

            IF OBJECT_ID('tblOverdueWarning', 'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[tblOverdueWarning] (
                    [WarningID] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [TicketID] INT NOT NULL,
                    [UserID] INT NOT NULL,
                    [OverdueDays] INT NOT NULL DEFAULT 1,
                    [SeverityLevel] NVARCHAR(30) NOT NULL DEFAULT N'Nhắc nhở',
                    [OverdueBookCount] INT NOT NULL DEFAULT 1,
                    [BookTitles] NVARCHAR(1000) NULL,
                    [WarningStatus] NVARCHAR(50) NOT NULL DEFAULT N'Chưa nhắc nhở',
                    [ReminderCount] INT NOT NULL DEFAULT 0,
                    [LastRemindedDate] DATETIME NULL,
                    [RemindedBy] NVARCHAR(100) NULL,
                    [ReminderNote] NVARCHAR(500) NULL,
                    [ResolvedDate] DATETIME NULL,
                    [CreatedDate] DATETIME NOT NULL DEFAULT GETDATE(),
                    [UpdatedDate] DATETIME NOT NULL DEFAULT GETDATE(),
                    CONSTRAINT [UQ_tblOverdueWarning_TicketID] UNIQUE ([TicketID])
                );
            END

            IF OBJECT_ID('tblReaderNotification', 'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[tblReaderNotification] (
                    [NotificationID] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [UserID] INT NOT NULL,
                    [TicketID] INT NOT NULL,
                    [WarningID] INT NULL,
                    [TicketCode] NVARCHAR(50) NOT NULL DEFAULT N'',
                    [BookTitles] NVARCHAR(1000) NOT NULL DEFAULT N'',
                    [OverdueDays] INT NOT NULL DEFAULT 0,
                    [DueDate] DATETIME NULL,
                    [SeverityLevel] NVARCHAR(30) NOT NULL DEFAULT N'Nhắc nhở',
                    [Title] NVARCHAR(200) NOT NULL DEFAULT N'',
                    [Message] NVARCHAR(1500) NOT NULL DEFAULT N'',
                    [IsRead] BIT NOT NULL DEFAULT 0,
                    [ReadDate] DATETIME NULL,
                    [CreatedDate] DATETIME NOT NULL DEFAULT GETDATE(),
                    [CreatedBy] NVARCHAR(100) NULL
                );
                CREATE INDEX [IX_tblReaderNotification_User_Read] ON [dbo].[tblReaderNotification] ([UserID], [IsRead], [CreatedDate] DESC);
            END

            IF OBJECT_ID('tblStaffNotification', 'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[tblStaffNotification] (
                    [NotificationID] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [UserID] INT NOT NULL,
                    [Title] NVARCHAR(200) NOT NULL,
                    [Message] NVARCHAR(1500) NOT NULL,
                    [Category] NVARCHAR(30) NOT NULL,
                    [NotificationType] NVARCHAR(50) NOT NULL,
                    [EventKey] NVARCHAR(120) NOT NULL,
                    [RelatedID] BIGINT NULL,
                    [ActionUrl] NVARCHAR(300) NULL,
                    [IsRead] BIT NOT NULL DEFAULT 0,
                    [ReadAt] DATETIME NULL,
                    [IsClosed] BIT NOT NULL DEFAULT 0,
                    [IsDeleted] BIT NOT NULL DEFAULT 0,
                    [CreatedAt] DATETIME NOT NULL DEFAULT GETDATE(),
                    [UpdatedAt] DATETIME NOT NULL DEFAULT GETDATE()
                );
                CREATE UNIQUE INDEX [UX_tblStaffNotification_User_Event] ON [dbo].[tblStaffNotification] ([UserID], [EventKey]);
                CREATE INDEX [IX_tblStaffNotification_User_Read] ON [dbo].[tblStaffNotification] ([UserID], [IsDeleted], [IsRead], [CreatedAt] DESC);
            END

            IF OBJECT_ID('tblChatAudit', 'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[tblChatAudit] (
                    [AuditID] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [UserID] INT NULL,
                    [UserName] NVARCHAR(100) NULL,
                    [Role] NVARCHAR(30) NULL,
                    [RawMessage] NVARCHAR(1000) NULL,
                    [Action] NVARCHAR(50) NULL,
                    [Target] NVARCHAR(200) NULL,
                    [Result] NVARCHAR(1000) NULL,
                    [Success] BIT NOT NULL DEFAULT 0,
                    [CreatedDate] DATETIME NOT NULL DEFAULT GETDATE()
                );
            END

            IF OBJECT_ID('tblKnowledgeChunk', 'U') IS NULL
            BEGIN
                CREATE TABLE [dbo].[tblKnowledgeChunk] (
                    [ChunkID] BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    [SourceType] NVARCHAR(30) NOT NULL,
                    [SourceID] BIGINT NOT NULL,
                    [SourceTitle] NVARCHAR(300) NOT NULL,
                    [SourceUrl] NVARCHAR(300) NOT NULL,
                    [ChunkIndex] INT NOT NULL,
                    [Content] NVARCHAR(MAX) NOT NULL,
                    [ContentHash] VARCHAR(64) NOT NULL,
                    [EmbeddingModel] NVARCHAR(100) NOT NULL,
                    [Embedding] VARBINARY(MAX) NOT NULL
                );
                CREATE INDEX [IX_tblKnowledgeChunk_Source] ON [dbo].[tblKnowledgeChunk] ([SourceType], [SourceID]);
            END
        ");
    }
}
catch
{
    // Bỏ qua nếu CSDL chưa sẵn sàng trong lúc build hoặc thiết lập
}

// Tự động nạp dữ liệu mẫu CHỈ KHI ở môi trường Development/Demo và CSDL hoàn toàn trống
if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("EnableDemoDataSeeder"))
{
    try
    {
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DataContext>();
            DevelopmentDataSeeder.SeedIfEmpty(db);
        }
    }
    catch { }
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();

app.UseStaticFiles(new StaticFileOptions()
{
    FileProvider = new PhysicalFileProvider(
        Path.Combine(Directory.GetCurrentDirectory(), "uploads")
    ),
    RequestPath = "/files"
});

app.UseRouting();
app.UseSession();

// Cookie Authentication phải đứng TRƯỚC UseAuthorization
app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();

app.MapControllerRoute(
    name: "areas",
    pattern: "{area:exists}/{controller=Home}/{action=Index}/{id?}");

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

app.Run();