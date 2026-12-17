using System.Diagnostics;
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
        private readonly ChatErrorHandler _errorHandler;
        private readonly IMemoryCache _cache;
        private readonly ILogger<ChatController> _logger;

        public ChatController(
            AgentChatService agent,
            ChatErrorHandler errorHandler,
            IMemoryCache cache,
            ILogger<ChatController> logger)
        {
            _agent = agent;
            _errorHandler = errorHandler;
            _cache = cache;
            _logger = logger;
        }

        [HttpPost("ask")]
        public async Task<IActionResult> Ask([FromBody] ChatRequest? request, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();

            if (request == null)
            {
                string msg = ChatErrorHandler.GetFriendlyMessage(ChatErrorCategory.InvalidInput);
                return BadRequest(new { error = msg, reply = msg, category = nameof(ChatErrorCategory.InvalidInput), retryable = false });
            }

            var message = request.Message?.Trim();
            if (string.IsNullOrEmpty(message) || message.Length > 500)
            {
                string msg = ChatErrorHandler.GetFriendlyMessage(ChatErrorCategory.InvalidInput);
                return BadRequest(new { error = msg, reply = msg, category = nameof(ChatErrorCategory.InvalidInput), retryable = false });
            }

            // Giới hạn tần suất theo IP (tối đa 15 câu hỏi / phút)
            string ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            string rateKey = $"chat_rl_{ip}";
            int count = _cache.Get<int>(rateKey);
            if (count >= 15)
            {
                string msg = "Bạn đang gửi câu hỏi hơi nhanh. Vui lòng đợi một lát rồi thử lại nhé.";
                return StatusCode(429, new { error = msg, reply = msg, category = "RateLimited", retryable = true });
            }
            _cache.Set(rateKey, count + 1, TimeSpan.FromMinutes(1));

            // Chống xử lý trùng khi người dùng gửi liên tiếp trước khi yêu cầu trước hoàn tất
            string sessionId = HttpContext.Session.Id;
            string inflightKey = $"chat_inflight_{sessionId}";
            if (_cache.TryGetValue(inflightKey, out bool isInFlight) && isInFlight)
            {
                string msg = "Trợ lý AI đang xử lý câu hỏi trước của bạn. Bạn vui lòng đợi trong giây lát nhé.";
                return StatusCode(429, new { error = msg, reply = msg, category = "ConcurrentRequest", retryable = true });
            }
            _cache.Set(inflightKey, true, TimeSpan.FromMinutes(2));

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
            catch (Exception ex)
            {
                var err = _errorHandler.HandleException(
                    ex,
                    HttpContext,
                    nameof(ChatController),
                    sw.ElapsedMilliseconds,
                    HttpContext.RequestAborted.IsCancellationRequested);

                return StatusCode(err.StatusCode, new
                {
                    error = err.UserMessage,
                    reply = err.UserMessage,
                    category = err.Category.ToString(),
                    correlationId = err.CorrelationId,
                    retryable = err.Retryable
                });
            }
            finally
            {
                _cache.Remove(inflightKey);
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
