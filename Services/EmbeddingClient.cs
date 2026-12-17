using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using LibraryManagement.Helpers;
using Microsoft.Extensions.Options;

namespace LibraryManagement.Services
{
    public class EmbeddingClient
    {
        private readonly HttpClient _http;
        private readonly RagOptions _opt;

        public EmbeddingClient(HttpClient http, IOptions<RagOptions> options)
        {
            _http = http;
            _opt = options.Value;

            _http.BaseAddress = new Uri(_opt.EmbeddingEndpoint.TrimEnd('/') + "/");
            int timeoutSec = Math.Clamp(_opt.EmbeddingTimeoutSeconds, 5, 120);
            _http.Timeout = TimeSpan.FromSeconds(timeoutSec);
            if (!string.IsNullOrWhiteSpace(_opt.EmbeddingApiKey))
            {
                _http.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", _opt.EmbeddingApiKey);
            }
        }

        public async Task<float[]> EmbedOneAsync(string text, CancellationToken ct = default)
            => (await EmbedAsync(new[] { text }, ct))[0];

        public async Task<List<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
        {
            var result = new List<float[]>();
            int batchSize = Math.Max(1, _opt.EmbeddingBatchSize);

            for (int i = 0; i < texts.Count; i += batchSize)
            {
                var batch = texts.Skip(i).Take(batchSize).ToList();
                var response = await _http.PostAsJsonAsync("embeddings",
                    new { model = _opt.EmbeddingModel, input = batch }, ct);

                string body = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"API embedding trả về {(int)response.StatusCode}: {body}");
                }

                using var doc = JsonDocument.Parse(body);
                var items = doc.RootElement.GetProperty("data").EnumerateArray()
                    .OrderBy(e => e.GetProperty("index").GetInt32());

                foreach (var item in items)
                {
                    var vector = item.GetProperty("embedding").EnumerateArray()
                        .Select(x => x.GetSingle())
                        .ToArray();
                    result.Add(VectorHelper.Normalize(vector));
                }

                if (_opt.EmbeddingDelayMs > 0 && i + batchSize < texts.Count)
                {
                    await Task.Delay(_opt.EmbeddingDelayMs, ct);
                }
            }

            return result;
        }
    }
}
