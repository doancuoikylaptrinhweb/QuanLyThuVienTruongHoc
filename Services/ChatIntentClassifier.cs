using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LibraryManagement.Services
{
    public enum ChatIntent
    {
        GENERAL_FAQ,
        BOOK_SEARCH,
        CATEGORY_SEARCH,
        INVENTORY,
        BORROWING,
        EXTENSION_QUOTA,
        EXTENSION_GUIDE,
        BORROW_EXTENSION_BLOCKED,
        OVERDUE_POLICY,
        RAG,
        GENERAL_AI
    }

    public sealed class IntentTask
    {
        public ChatIntent Intent { get; init; }
        public string ClauseText { get; init; } = string.Empty;
        public string NormalizedClause { get; init; } = string.Empty;
        public bool IsGreeting { get; init; }
        public bool IsCategoryList { get; init; }
        public bool IsRulesOrGuide { get; init; }
        public bool IsUnsupportedWrite { get; init; }
        public string? SearchKeyword { get; init; }
        public string? BorrowSubAction { get; init; } // "summary", "due_date", "overdue", "eligibility", "history"
        public string? ExtensionHint { get; init; }
        public int ExtensionDays { get; init; } = 7;
    }

    public sealed class IntentClassificationResult
    {
        public ChatIntent PrimaryIntent => Tasks.Count > 0 ? Tasks[0].Intent : ChatIntent.GENERAL_AI;
        public List<IntentTask> Tasks { get; init; } = new();
        public bool IsMultiIntent => Tasks.Count > 1;
        public string NormalizedQuestion { get; init; } = string.Empty;
        public long ClassifyMs { get; init; }
    }

    /// <summary>
    /// Bộ phân loại ý định (Intent Classification) hỗ trợ tách câu hỏi đa ý định (Multi-Intent)
    /// và tách bạch tuyệt đối giữa tra cứu phiếu mượn cá nhân (BORROWING) với quy định chung (OVERDUE_POLICY / RAG).
    /// </summary>
    public class ChatIntentClassifier
    {
        public static string Normalize(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            string decomposed = text.Trim().Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (char c in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(c == 'đ' ? 'd' : (c == 'Đ' ? 'D' : c));
                }
            }
            return Regex.Replace(sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant(), @"\s+", " ").Trim();
        }

        public IntentClassificationResult Classify(string question)
        {
            var sw = Stopwatch.StartNew();
            string normFull = Normalize(question).TrimEnd('?', '!', '.');

            // Tách các vế độc lập nếu là câu hỏi ghép (phân tách bởi dấu phẩy, chấm phẩy hoặc " và ", " đồng thời ", " ngoài ra ")
            var rawClauses = SplitClauses(question);
            var tasks = new List<IntentTask>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);

            foreach (var clause in rawClauses)
            {
                var task = ClassifySingleClause(clause);
                string dedupKey = $"{task.Intent}:{task.BorrowSubAction}:{task.SearchKeyword}:{task.IsCategoryList}:{task.IsRulesOrGuide}:{task.IsGreeting}:{task.IsUnsupportedWrite}";
                if (seenKeys.Add(dedupKey))
                {
                    tasks.Add(task);
                }
            }

            // Nếu có cả nhiệm vụ cụ thể (BOOK_SEARCH/CATEGORY_SEARCH/INVENTORY/OVERDUE_POLICY/BORROWING) lẫn GENERAL_AI không rõ nghĩa do tách câu, loại bỏ GENERAL_AI thừa
            if (tasks.Count > 1 && tasks.Any(t => t.Intent != ChatIntent.GENERAL_AI))
            {
                tasks = tasks.Where(t => t.Intent != ChatIntent.GENERAL_AI || t.IsUnsupportedWrite).ToList();
            }

            if (tasks.Count == 0)
            {
                tasks.Add(new IntentTask { Intent = ChatIntent.GENERAL_AI, ClauseText = question, NormalizedClause = normFull });
            }

            sw.Stop();
            return new IntentClassificationResult
            {
                Tasks = tasks,
                NormalizedQuestion = normFull,
                ClassifyMs = sw.ElapsedMilliseconds
            };
        }

        private static List<string> SplitClauses(string question)
        {
            if (string.IsNullOrWhiteSpace(question)) return new List<string>();

            var parts = Regex.Split(
                question.Trim(),
                @"(?:\s*[,;]\s*|\s+(?:va|và|dong thoi|đồng thời|ngoai ra|ngoài ra)\s+)",
                RegexOptions.IgnoreCase);

            var result = parts
                .Select(p => p.Trim(' ', ',', ';', '?', '!', '.'))
                .Where(p => p.Length >= 3)
                .ToList();

            return result.Count > 0 ? result : new List<string> { question.Trim() };
        }

        private static IntentTask ClassifySingleClause(string clause)
        {
            string norm = Normalize(clause).TrimEnd('?', '!', '.');

            // 1. Chào hỏi đơn giản
            if (norm is "xin chao" or "chao" or "chao ban" or "hello" or "hi" or "ban la ai" or "alo")
            {
                return new IntentTask
                {
                    Intent = ChatIntent.GENERAL_FAQ,
                    ClauseText = clause,
                    NormalizedClause = norm,
                    IsGreeting = true
                };
            }

            // 2. Yêu cầu ghi/sửa/xóa dữ liệu không hỗ trợ
            bool isUnsupportedWrite =
                Regex.IsMatch(norm, @"\b(xoa|them|sua|cap nhat)\b.*\b(sach|cuon|tai khoan|doc gia|the loai)\b") ||
                Regex.IsMatch(norm, @"\b(huy|xoa)\b.*\bphieu\b") ||
                norm.Contains("doi mat khau");

            if (isUnsupportedWrite)
            {
                return new IntentTask
                {
                    Intent = ChatIntent.GENERAL_AI,
                    ClauseText = clause,
                    NormalizedClause = norm,
                    IsUnsupportedWrite = true
                };
            }

            // 3. Đại từ nối tiếp ngữ cảnh lượt trước
            bool hasFollowUpPronoun =
                norm.Contains("cuon do") || norm.Contains("quyen do") ||
                norm.Contains("sach do") || norm.Contains("cuon nay") ||
                norm.Contains("quyen nay") || norm.Contains("tac gia do");
            if (hasFollowUpPronoun)
            {
                return new IntentTask
                {
                    Intent = ChatIntent.GENERAL_AI,
                    ClauseText = clause,
                    NormalizedClause = norm
                };
            }

            // 4. Phân tách rõ các câu hỏi liên quan gia hạn: tra cứu lượt (chỉ đọc), hướng dẫn cách gia hạn, và chặn thực hiện gia hạn qua hội thoại
            if (norm.Contains("gia han") || norm.Contains("muon sach lau hon") || norm.Contains("muon lau hon"))
            {
                bool asksQuota =
                    norm.Contains("con bao nhieu luot") || norm.Contains("con may luot") ||
                    norm.Contains("con duoc gia han") || norm.Contains("may lan") ||
                    norm.Contains("bao nhieu lan") || norm.Contains("so luot");
                if (asksQuota)
                {
                    return new IntentTask
                    {
                        Intent = ChatIntent.EXTENSION_QUOTA,
                        ClauseText = clause,
                        NormalizedClause = norm
                    };
                }

                bool asksHowTo =
                    norm.Contains("cach gia han") || norm.Contains("lam sao de gia han") ||
                    norm.Contains("huong dan gia han") || norm.Contains("muon biet cach gia han");
                if (asksHowTo)
                {
                    return new IntentTask
                    {
                        Intent = ChatIntent.EXTENSION_GUIDE,
                        ClauseText = clause,
                        NormalizedClause = norm
                    };
                }

                return new IntentTask
                {
                    Intent = ChatIntent.BORROW_EXTENSION_BLOCKED,
                    ClauseText = clause,
                    NormalizedClause = norm
                };
            }

            // Chặn các câu "Đồng ý" / "Xác nhận" / "Hủy gia hạn" đứng riêng lẻ để không tiếp tục luồng xác nhận gia hạn cũ
            if (norm is "dong y" or "xac nhan" or "dong y gia han" or "xac nhan gia han" or "huy gia han" or "khong gia han"
                || Regex.IsMatch(norm, @"^(dong y|xac nhan|huy)\s+(gia han\s+)?(phieu\s+)?PM\s*0*\d+$", RegexOptions.IgnoreCase))
            {
                return new IntentTask
                {
                    Intent = ChatIntent.BORROW_EXTENSION_BLOCKED,
                    ClauseText = clause,
                    NormalizedClause = norm
                };
            }

            // 5. OVERDUE_POLICY: Quy định trả sách quá hạn, phí trả muộn (kiểm tra TRƯỚC BORROWING để không nhầm với quá hạn cá nhân)
            bool isGeneralOverduePolicy =
                norm.Contains("quy dinh") || norm.Contains("noi quy") ||
                norm.Contains("tinh phi") || norm.Contains("phi tra") ||
                norm.Contains("phi phat") || norm.Contains("muc phi") ||
                norm.Contains("phat qua han") || norm.Contains("tra muon") ||
                (norm.Contains("qua han") && (norm.Contains("the nao") || norm.Contains("bao nhieu") || norm.Contains("ra sao")));

            bool hasPersonalPronoun = Regex.IsMatch(norm, @"\b(toi|minh|cua toi|cua minh|em)\b");

            if (isGeneralOverduePolicy && !hasPersonalPronoun)
            {
                bool isStrictlyOverdue =
                    norm.Contains("qua han") || norm.Contains("tra muon") ||
                    norm.Contains("tinh phi") || norm.Contains("phi ") || norm.Contains("phat");

                return new IntentTask
                {
                    Intent = isStrictlyOverdue ? ChatIntent.OVERDUE_POLICY : ChatIntent.RAG,
                    ClauseText = clause,
                    NormalizedClause = norm,
                    IsRulesOrGuide = true
                };
            }

            // 5. BORROWING: CHỈ kích hoạt khi người dùng hỏi về phiếu mượn / sách đang mượn / hạn trả / quá hạn của CHÍNH tài khoản mình
            bool asksBorrowPersonal = hasPersonalPronoun && (
                norm.Contains("dang muon") || norm.Contains("phieu muon") ||
                norm.Contains("lich su muon") || norm.Contains("han tra") ||
                norm.Contains("den han") || norm.Contains("qua han") ||
                norm.Contains("muon them") || norm.Contains("duoc muon") ||
                norm.Contains("co the muon") || norm.Contains("sach nao") ||
                norm.Contains("cuon nao") || norm.Contains("bao nhieu cuon") ||
                norm.Contains("bao nhieu sach"));

            if (asksBorrowPersonal)
            {
                string subAction = "summary";
                if (norm.Contains("qua han")) subAction = "overdue";
                else if (norm.Contains("han tra") || norm.Contains("den han")) subAction = "due_date";
                else if (norm.Contains("muon them") || norm.Contains("duoc muon") || norm.Contains("du dieu kien") || norm.Contains("gioi han")) subAction = "eligibility";
                else if (norm.Contains("lich su muon")) subAction = "history";

                return new IntentTask
                {
                    Intent = ChatIntent.BORROWING,
                    ClauseText = clause,
                    NormalizedClause = norm,
                    BorrowSubAction = subAction
                };
            }

            // 6. GENERAL_FAQ: Giờ mở cửa, địa chỉ, hotline, email
            bool isFaq =
                norm.Contains("mo cua") || norm.Contains("dong cua") ||
                norm.Contains("gio lam viec") || norm.Contains("khung gio") ||
                norm.Contains("may gio") || norm.Contains("dia chi") ||
                norm.Contains("o dau") || norm.Contains("dia diem") ||
                norm.Contains("hotline") || norm.Contains("so dien thoai") ||
                norm.Contains("lien he") || norm.Contains("email");

            if (isFaq && !norm.Contains("sach") && !norm.Contains("phieu"))
            {
                return new IntentTask
                {
                    Intent = ChatIntent.GENERAL_FAQ,
                    ClauseText = clause,
                    NormalizedClause = norm
                };
            }

            // 7. INVENTORY: Kiểm tra tồn kho / số lượng còn trong kho
            bool isStockIntent =
                norm.Contains("con bao nhieu") || norm.Contains("con may") ||
                norm.Contains("con sach") || norm.Contains("ton kho") ||
                norm.Contains("so luong") || norm.Contains("con khong") ||
                norm.Contains("co the cho muon") || norm.Contains("san sang cho muon") ||
                norm.Contains("con trong kho");

            bool asksContentToo =
                norm.Contains("tom tat") || norm.Contains("noi dung") ||
                norm.Contains("noi ve gi") || norm.Contains("gioi thieu") ||
                norm.Contains("review");

            if (isStockIntent && !asksContentToo)
            {
                return new IntentTask
                {
                    Intent = ChatIntent.INVENTORY,
                    ClauseText = clause,
                    NormalizedClause = norm
                };
            }

            // 8. RAG: Hướng dẫn sử dụng / nội quy / tóm tắt nội dung sách
            bool isGuide =
                norm.Contains("huong dan") || norm.Contains("cach muon") ||
                norm.Contains("cach tra") || norm.Contains("quy trinh muon") ||
                norm.Contains("quy trinh tra") || norm.Contains("dieu kien muon");

            if (isGuide)
            {
                return new IntentTask
                {
                    Intent = ChatIntent.RAG,
                    ClauseText = clause,
                    NormalizedClause = norm,
                    IsRulesOrGuide = true
                };
            }

            if (asksContentToo)
            {
                return new IntentTask
                {
                    Intent = ChatIntent.RAG,
                    ClauseText = clause,
                    NormalizedClause = norm
                };
            }

            // 9. CATEGORY_SEARCH: Liệt kê thể loại hoặc tìm sách theo chủ đề/thể loại ("có sách về <chủ đề> không")
            bool isCategoryList =
                (norm.Contains("the loai") || norm.Contains("loai sach") || norm.Contains("danh muc")) &&
                (norm.Contains("nhung") || norm.Contains("co gi") || norm.Contains("nao") || norm.Contains("liet ke") || norm.Contains("bao nhieu"));

            if (isCategoryList)
            {
                return new IntentTask
                {
                    Intent = ChatIntent.CATEGORY_SEARCH,
                    ClauseText = clause,
                    NormalizedClause = norm,
                    IsCategoryList = true
                };
            }

            var topicMatch = Regex.Match(norm, @"(?:thu vien\s+)?(?:co\s+)?sach\s+(?:ve|thuoc\s+the\s+loai|the\s+loai)\s+(.+?)(?:\s+khong|\s+ko)?$", RegexOptions.IgnoreCase);
            if (topicMatch.Success)
            {
                string topic = topicMatch.Groups[1].Value.Trim();
                if (topic.Length >= 2)
                {
                    return new IntentTask
                    {
                        Intent = ChatIntent.CATEGORY_SEARCH,
                        ClauseText = clause,
                        NormalizedClause = norm,
                        SearchKeyword = topic
                    };
                }
            }

            // 10. BOOK_SEARCH: Tìm sách theo tên / mã / từ khóa
            string? keyword = ExtractBookSearchKeyword(norm);
            if (!string.IsNullOrWhiteSpace(keyword))
            {
                return new IntentTask
                {
                    Intent = ChatIntent.BOOK_SEARCH,
                    ClauseText = clause,
                    NormalizedClause = norm,
                    SearchKeyword = keyword
                };
            }

            return new IntentTask
            {
                Intent = ChatIntent.GENERAL_AI,
                ClauseText = clause,
                NormalizedClause = norm
            };
        }

        private static string? ExtractBookSearchKeyword(string norm)
        {
            if (norm.Contains("goi y") || norm.Contains("tu van"))
            {
                return null;
            }

            var patterns = new[]
            {
                @"^(?:hay\s+)?(?:tim|tra cuu|kiem|cho toi xem|xem)\s+(?:cuon\s+|quyen\s+)?sach\s+(.+)$",
                @"^(?:thu vien\s+)?(?:co\s+)?sach\s+(.+?)\s+(?:khong|ko)$"
            };

            foreach (var p in patterns)
            {
                var m = Regex.Match(norm, p, RegexOptions.IgnoreCase);
                if (m.Success)
                {
                    string kw = m.Groups[1].Value.Trim();
                    if (kw.Length >= 2 && kw != "nao" && kw != "gi")
                    {
                        return kw;
                    }
                }
            }

            return null;
        }
    }
}
