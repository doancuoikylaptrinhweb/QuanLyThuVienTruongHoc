using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.SemanticKernel;

namespace LibraryManagement.Services
{
    public enum ChatErrorCategory
    {
        BookNotFound,
        RagNotFound,
        BorrowNotFound,
        Unauthenticated,
        Forbidden,
        SqlConnectionError,
        AiServiceError,
        AiTimeout,
        FunctionCallingError,
        JsonParseError,
        InvalidInput,
        UnsupportedFeature,
        UnknownSystemError
    }

    public sealed class ChatException : Exception
    {
        public ChatErrorCategory Category { get; }
        public string ServiceName { get; }

        public ChatException(ChatErrorCategory category, string serviceName, string? internalMessage = null, Exception? inner = null)
            : base(internalMessage ?? category.ToString(), inner)
        {
            Category = category;
            ServiceName = serviceName;
        }
    }

    public sealed class ChatErrorResponse
    {
        public int StatusCode { get; init; }
        public ChatErrorCategory Category { get; init; }
        public string UserMessage { get; init; } = string.Empty;
        public string CorrelationId { get; init; } = string.Empty;
        public bool Retryable { get; init; }
    }

    /// <summary>
    /// Cơ chế xử lý lỗi tập trung cho Chatbot AI Thư viện.
    /// Phân tách rõ kết quả rỗng hợp lệ và lỗi kỹ thuật; không bao giờ lộ Exception, StackTrace, SQL hay tiếng Anh ra frontend.
    /// </summary>
    public class ChatErrorHandler
    {
        private readonly ILogger<ChatErrorHandler> _logger;

        public ChatErrorHandler(ILogger<ChatErrorHandler> logger)
        {
            _logger = logger;
        }

        public static string GetFriendlyMessage(ChatErrorCategory category) => category switch
        {
            ChatErrorCategory.BookNotFound =>
                "Xin lỗi bạn! Mình chưa tìm thấy cuốn sách này trong thư viện. Bạn vui lòng kiểm tra lại tên sách hoặc mã sách nhé.",
            ChatErrorCategory.RagNotFound =>
                "Xin lỗi bạn! Hiện mình chưa tìm thấy thông tin này trong tài liệu hướng dẫn và cơ sở tri thức của thư viện. Bạn có thể thử diễn đạt khác hoặc xem thêm tại mục Tra cứu nhé.",
            ChatErrorCategory.BorrowNotFound =>
                "Hiện tại tài khoản của bạn chưa có phiếu mượn sách nào.",
            ChatErrorCategory.Unauthenticated =>
                "Bạn vui lòng [Đăng nhập tài khoản thư viện](/Auth/Login) để sử dụng chức năng tra cứu thông tin mượn trả cá nhân nhé.",
            ChatErrorCategory.Forbidden =>
                "Bạn không có quyền truy cập thông tin này. Trợ lý chỉ hỗ trợ tra cứu dữ liệu thuộc tài khoản của chính bạn.",
            ChatErrorCategory.SqlConnectionError =>
                "Hệ thống tra cứu thư viện đang tạm thời gặp sự cố. Bạn vui lòng thử lại sau nhé.",
            ChatErrorCategory.AiServiceError =>
                "Trợ lý AI hiện đang tạm gián đoạn kết nối. Bạn vui lòng thử lại sau ít phút nhé.",
            ChatErrorCategory.AiTimeout =>
                "Xin lỗi bạn! Trợ lý AI đang xử lý lâu hơn dự kiến nên chưa thể trả lời câu hỏi này. Bạn vui lòng thử lại sau ít phút nhé.",
            ChatErrorCategory.FunctionCallingError =>
                "Xin lỗi bạn! Quá trình tra cứu dữ liệu từ hệ thống thư viện chưa hoàn tất. Bạn vui lòng thử gửi lại câu hỏi nhé.",
            ChatErrorCategory.JsonParseError =>
                "Xin lỗi bạn! Dữ liệu phản hồi chưa đúng định dạng mong muốn. Bạn vui lòng thử gửi lại câu hỏi nhé.",
            ChatErrorCategory.InvalidInput =>
                "Nội dung câu hỏi chưa hợp lệ hoặc đang để trống. Bạn vui lòng nhập từ 1 đến 500 ký tự nhé.",
            ChatErrorCategory.UnsupportedFeature =>
                "Xin lỗi bạn! Hiện tại trợ lý AI chỉ hỗ trợ tra cứu sách, tồn kho, nội quy và thông tin mượn trả cá nhân, chưa hỗ trợ thực hiện thao tác thay đổi dữ liệu.",
            _ =>
                "Xin lỗi bạn! Hệ thống đang gặp sự cố ngoài ý muốn nên chưa thể xử lý yêu cầu này. Bạn vui lòng thử lại sau nhé."
        };

        public static int GetHttpStatusCode(ChatErrorCategory category) => category switch
        {
            ChatErrorCategory.InvalidInput => StatusCodes.Status400BadRequest,
            ChatErrorCategory.Unauthenticated => StatusCodes.Status401Unauthorized,
            ChatErrorCategory.Forbidden => StatusCodes.Status403Forbidden,
            ChatErrorCategory.AiTimeout => StatusCodes.Status504GatewayTimeout,
            ChatErrorCategory.AiServiceError => StatusCodes.Status502BadGateway,
            ChatErrorCategory.SqlConnectionError => StatusCodes.Status503ServiceUnavailable,
            ChatErrorCategory.BookNotFound or ChatErrorCategory.RagNotFound or ChatErrorCategory.BorrowNotFound or ChatErrorCategory.UnsupportedFeature => StatusCodes.Status200OK,
            _ => StatusCodes.Status500InternalServerError
        };

        public static bool IsRetryable(ChatErrorCategory category) => category is
            ChatErrorCategory.AiTimeout or
            ChatErrorCategory.AiServiceError or
            ChatErrorCategory.SqlConnectionError or
            ChatErrorCategory.FunctionCallingError or
            ChatErrorCategory.JsonParseError or
            ChatErrorCategory.UnknownSystemError;

        public ChatErrorResponse HandleException(
            Exception ex,
            HttpContext? httpContext,
            string serviceName,
            long elapsedMs,
            bool clientDisconnected = false)
        {
            string correlationId = ResolveCorrelationId(httpContext);
            var category = ClassifyException(ex, clientDisconnected);
            string sanitizedMsg = SanitizeForLog(ex.Message);

            if (category is ChatErrorCategory.Unauthenticated or ChatErrorCategory.Forbidden or ChatErrorCategory.InvalidInput)
            {
                _logger.LogWarning(
                    "Chatbot handled [{CorrelationId}] Category={Category} Service={Service} ElapsedMs={ElapsedMs} ExType={ExType}",
                    correlationId, category, serviceName, elapsedMs, ex.GetType().Name);
            }
            else
            {
                _logger.LogError(
                    ex,
                    "Chatbot error [{CorrelationId}] Category={Category} Service={Service} ElapsedMs={ElapsedMs} ExType={ExType} Detail={Detail}",
                    correlationId, category, serviceName, elapsedMs, ex.GetType().Name, sanitizedMsg);
            }

            return new ChatErrorResponse
            {
                StatusCode = GetHttpStatusCode(category),
                Category = category,
                UserMessage = GetFriendlyMessage(category),
                CorrelationId = correlationId,
                Retryable = IsRetryable(category)
            };
        }

        public static ChatErrorCategory ClassifyException(Exception ex, bool clientDisconnected = false)
        {
            foreach (var current in FlattenExceptions(ex))
            {
                if (current is ChatException ce)
                {
                    return ce.Category;
                }
                if (current is AiConfigurationException)
                {
                    return ChatErrorCategory.AiServiceError;
                }
                if (current is UnauthorizedAccessException)
                {
                    return ChatErrorCategory.Unauthenticated;
                }
                if (current is SqlException || current is DbUpdateException)
                {
                    return ChatErrorCategory.SqlConnectionError;
                }
                if (current is TimeoutException)
                {
                    return ChatErrorCategory.AiTimeout;
                }
                if (current is TaskCanceledException or OperationCanceledException)
                {
                    return clientDisconnected ? ChatErrorCategory.UnknownSystemError : ChatErrorCategory.AiTimeout;
                }
                if (current is JsonException)
                {
                    return ChatErrorCategory.JsonParseError;
                }
                if (current is HttpOperationException httpOp)
                {
                    if (httpOp.StatusCode == HttpStatusCode.RequestTimeout || httpOp.StatusCode == HttpStatusCode.GatewayTimeout)
                    {
                        return ChatErrorCategory.AiTimeout;
                    }
                    if (httpOp.StatusCode == HttpStatusCode.Unauthorized || httpOp.StatusCode == HttpStatusCode.Forbidden)
                    {
                        return ChatErrorCategory.AiServiceError;
                    }
                    return ChatErrorCategory.AiServiceError;
                }
                if (current is HttpRequestException)
                {
                    return ChatErrorCategory.AiServiceError;
                }
                if (current is KernelException)
                {
                    return ChatErrorCategory.FunctionCallingError;
                }
            }

            return ChatErrorCategory.UnknownSystemError;
        }

        private static IEnumerable<Exception> FlattenExceptions(Exception root)
        {
            var queue = new Queue<Exception>();
            var visited = new HashSet<Exception>();
            queue.Enqueue(root);

            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (!visited.Add(cur)) continue;
                yield return cur;

                if (cur is AggregateException agg)
                {
                    foreach (var inner in agg.InnerExceptions)
                    {
                        queue.Enqueue(inner);
                    }
                }
                else if (cur is TargetInvocationException tie && tie.InnerException != null)
                {
                    queue.Enqueue(tie.InnerException);
                }
                else if (cur.InnerException != null)
                {
                    queue.Enqueue(cur.InnerException);
                }
            }
        }

        private static string ResolveCorrelationId(HttpContext? httpContext)
        {
            string? raw = Activity.Current?.Id ?? httpContext?.TraceIdentifier;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            }
            string compact = new string(raw.Where(char.IsLetterOrDigit).ToArray());
            return compact.Length >= 8 ? compact[^8..].ToUpperInvariant() : compact.ToUpperInvariant();
        }

        private static string SanitizeForLog(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return string.Empty;
            string s = System.Text.RegularExpressions.Regex.Replace(message, @"gsk_[A-Za-z0-9_\-]+", "[REDACTED_KEY]");
            s = System.Text.RegularExpressions.Regex.Replace(s, @"(?i)(password|pwd|api[_-]?key|token)\s*[:=]\s*[^\s,;]+", "$1=[REDACTED]");
            return s.Length > 300 ? s[..300] + "..." : s;
        }
    }
}
