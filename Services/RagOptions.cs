namespace LibraryManagement.Services
{
    public class RagOptions
    {
        public string EmbeddingEndpoint { get; set; } = "http://localhost:11434/v1";
        public string EmbeddingApiKey { get; set; } = string.Empty;
        public string EmbeddingModel { get; set; } = "bge-m3";
        public int EmbeddingBatchSize { get; set; } = 16;
        public int EmbeddingDelayMs { get; set; } = 0;

        public int ChunkSize { get; set; } = 800;
        public int ChunkOverlap { get; set; } = 150;

        public float MinScore { get; set; } = 0.45f;
        public int TopK { get; set; } = 5;
    }
}
