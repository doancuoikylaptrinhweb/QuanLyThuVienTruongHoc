using LibraryManagement.Helpers;
using LibraryManagement.Models;
using LibraryManagement.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace LibraryManagement.Controllers
{
    [ApiController]
    [Route("api/chat")]
    public class ChatController : ControllerBase
    {
        private const string HistoryKey = "LibraryChatHistory";
        private const int MaxMessages = 12;

        private readonly AgentChatService _agent;
        private readonly IMemoryCache _cache;
        private readonly ILogger<ChatController> _logger;
        private readonly IWebHostEnvironment _env;

        public ChatController(
            AgentChatService agent,
            IMemoryCache cache,
            ILogger<ChatController> logger,
            IWebHostEnvironment env)
        {
            _agent = agent;
            _cache = cache;
            _logger = logger;
            _env = env;
        }

        [HttpPost("ask")]
        public async Task<IActionResult> Ask([FromBody] ChatRequest? request, CancellationToken ct)
        {
            if (request == null)
            {
                return BadRequest(new { error = "Dữ liệu gửi lên không hợp lệ (Request body rỗng)." });
            }

            var message = request.Message?.Trim();
            if (string.IsNullOrEmpty(message) || message.Length > 500)
            {
                return BadRequest(new { error = "Tin nhắn không hợp lệ (1–500 ký tự)." });
            }

            // Giới hạn tần suất theo IP (tối đa 15 câu hỏi / phút)
            string ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            string rateKey = $"chat_rl_{ip}";
            int count = _cache.Get<int>(rateKey);
            if (count >= 15)
            {
                return StatusCode(429, new { error = "Bạn đang gửi quá nhanh. Vui lòng đợi một lát rồi thử lại." });
            }
            _cache.Set(rateKey, count + 1, TimeSpan.FromMinutes(1));

            var turns = HttpContext.Session.Get<List<ChatTurn>>(HistoryKey) ?? new List<ChatTurn>();

            try
            {
                var answer = await _agent.AnswerAsync(message, turns, ct);

                turns.Add(new ChatTurn { Role = "user", Content = message });
                turns.Add(new ChatTurn { Role = "assistant", Content = answer.Text });
                if (turns.Count > MaxMessages)
                {
                    turns = turns.Skip(turns.Count - MaxMessages).ToList();
                }
                HttpContext.Session.Set(HistoryKey, turns);

                return Ok(new { reply = answer.Text, sources = answer.Sources });
            }
            catch (AiConfigurationException ex)
            {
                _logger.LogWarning(ex, "Thiếu cấu hình AI:ApiKey");
                return StatusCode(500, new
                {
                    error = "Hệ thống AI chưa được cấu hình Groq API Key (AI:ApiKey). Vui lòng thiết lập User Secrets trước khi sử dụng."
                });
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.LogWarning(ex, "Truy cập trái phép trong Chatbot");
                return StatusCode(401, new { error = "Vui lòng đăng nhập để sử dụng chức năng này." });
            }
            catch (HttpRequestException ex)
            {
                _logger.LogError(ex, "Lỗi kết nối dịch vụ AI/Embedding: {Message}", ex.Message);
                string err = _env.IsDevelopment()
                    ? $"Lỗi kết nối dịch vụ AI: {ex.Message}"
                    : "Không thể kết nối tới dịch vụ AI hoặc Ollama. Vui lòng thử lại sau.";
                return StatusCode(500, new { error = err });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi hệ thống khi xử lý /api/chat/ask: {Message}", ex.Message);
                string err = _env.IsDevelopment()
                    ? $"Lỗi hệ thống: {ex.Message}"
                    : "Đã xảy ra lỗi hệ thống khi xử lý yêu cầu. Vui lòng thử lại sau.";
                return StatusCode(500, new { error = err });
            }
        }

        [HttpPost("reset")]
        public IActionResult Reset()
        {
            HttpContext.Session.Remove(HistoryKey);
            return Ok(new { ok = true });
        }
    }
}
