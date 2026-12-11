namespace LibraryManagement.Models
{
    public class ChatRequest
    {
        public string Message { get; set; } = string.Empty;
    }

    public class ChatTurn
    {
        public string Role { get; set; } = "user"; // user | assistant
        public string Content { get; set; } = string.Empty;
    }

    public class SourceDto
    {
        public string Label { get; set; } = string.Empty; // "Nguồn 1"
        public string SourceType { get; set; } = string.Empty; // Book | Author | Guide
        public long SourceID { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
    }
}
