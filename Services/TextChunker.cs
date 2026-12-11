using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace LibraryManagement.Services
{
    public static class TextChunker
    {
        // Bỏ thẻ HTML và chuẩn hóa khoảng trắng; dòng mới giữ lại ở cuối đoạn văn
        public static string CleanHtml(string? html)
        {
            if (string.IsNullOrWhiteSpace(html)) return string.Empty;

            string text = Regex.Replace(html, @"<(script|style)[^>]*>.*?</\1>", " ",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"<(br|/p|/div|/h[1-6]|/li)[^>]*>", "\n",
                RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"<[^>]+>", " ");
            text = WebUtility.HtmlDecode(text);
            text = Regex.Replace(text, @"[ \t\u00A0]+", " ");
            text = Regex.Replace(text, @"\s*\n\s*", "\n");

            return text.Trim().Normalize(NormalizationForm.FormC);
        }

        // Cắt thành các đoạn xấp xỉ `size` ký tự, tôn trọng ranh giới câu, có overlap
        public static List<string> Split(string text, int size, int overlap)
        {
            var chunks = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return chunks;
            if (size < 100) size = 100;
            if (overlap >= size) overlap = size / 4;

            var sentences = Regex.Split(text, @"(?<=[\.\!\?])\s+|\n")
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .SelectMany(s => HardSplit(s, size))
                .ToList();

            var current = new StringBuilder();
            foreach (var s in sentences)
            {
                if (current.Length > 0 && current.Length + s.Length + 1 > size)
                {
                    string chunk = current.ToString().Trim();
                    chunks.Add(chunk);
                    current.Clear();

                    string tail = Tail(chunk, overlap);
                    if (tail.Length > 0) current.Append(tail).Append(' ');
                }
                current.Append(s).Append(' ');
            }

            string last = current.ToString().Trim();
            if (last.Length > 0) chunks.Add(last);
            return chunks;
        }

        private static IEnumerable<string> HardSplit(string s, int size)
        {
            if (s.Length <= size)
            {
                yield return s;
                yield break;
            }
            for (int i = 0; i < s.Length; i += size)
            {
                yield return s.Substring(i, Math.Min(size, s.Length - i));
            }
        }

        private static string Tail(string chunk, int overlap)
        {
            if (overlap <= 0 || chunk.Length <= overlap) return string.Empty;
            string tail = chunk.Substring(chunk.Length - overlap);
            int space = tail.IndexOf(' ');
            return space >= 0 ? tail.Substring(space + 1) : tail;
        }
    }
}
