using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LibraryManagement.Models
{
    [Table("tblKnowledgeChunk")]
    public class tblKnowledgeChunk
    {
        [Key]
        public long ChunkID { get; set; }

        [StringLength(30)]
        public string SourceType { get; set; } = "Book"; // Book | Author | Guide

        public long SourceID { get; set; }

        [StringLength(300)]
        public string SourceTitle { get; set; } = string.Empty;

        [StringLength(300)]
        public string SourceUrl { get; set; } = string.Empty;

        public int ChunkIndex { get; set; }

        public string Content { get; set; } = string.Empty;

        [StringLength(64)]
        public string ContentHash { get; set; } = string.Empty;

        [StringLength(100)]
        public string EmbeddingModel { get; set; } = string.Empty;

        public byte[] Embedding { get; set; } = Array.Empty<byte>();
    }
}
